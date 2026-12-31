using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Hn.Core.Duplex;
using Hn.Core.Pages;

namespace Hn.Station;

/// <summary>
/// 站点单 worker 三模式调度器（镜像 <c>local_print_tool/station/job_runner.py</c>）：
///   · dry-run（T3 最小 PDF 替身，不触真实打印）；
///   · 真实打印（方案 S：单面 / 自动双面 / 手动双面两趟，含保活、FAULT、半成品补救）；
///   · 站点策略（云端 capabilities 覆盖本地配置、人工起打闸门、云端指令消费）。
/// 单线程顺序执行轮次；仅打印保活在后台线程访问 cloud 的 SendNowAsync（异常全部吞掉）。
/// </summary>
public sealed class StationRunner : IDisposable
{
    private sealed class ApprovedStart
    {
        public string TaskId { get; init; } = "";
        public string OrderId { get; init; } = "";
        public string CmdId { get; init; } = "";
        public double ExpiresAt { get; init; }
    }

    private sealed class FlipState
    {
        public IncomingTask Task { get; init; } = new();
        public string PdfPath { get; init; } = "";
        public PrintPlan? Plan { get; init; }
        public int TotalPages { get; init; }
        public int EffectivePages { get; init; }
        public int Sheets { get; init; }
        public bool SecondRotate180 { get; init; }
        public bool DryRun { get; init; }
        public StationPrintOptions? Options { get; init; }
        public double EnteredAt { get; init; }
    }

    private const long MaxDownloadBytes = 100L * 1024 * 1024;

    private static readonly HashSet<string> RealSuffixes = new(StringComparer.Ordinal)
    {
        ".pdf", ".doc", ".docx", ".wps", ".rtf", ".xls", ".xlsx", ".et",
        ".ppt", ".pptx", ".dps", ".txt", ".csv", ".md",
        ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".webp", ".tif", ".tiff",
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly StationConfig _config;
    private readonly StationLedger _ledger;
    private readonly IStationCloud _cloud;
    private readonly Func<StationLedger, string, StationConfig, int, string>? _renderer;
    private readonly TimeProvider _clock;
    private readonly IStationLog _log;
    private readonly double _keepaliveInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    private IStationPrinter? _printer;
    private bool _ownsPrinter;
    private bool _disposed;

    private DateTime? _configMtime;
    private readonly JsonObject _cloudCaps = new();
    private readonly Dictionary<string, IncomingTask> _heldStart = new(StringComparer.Ordinal);
    private readonly List<ApprovedStart> _approvedStart = new();
    private FlipState? _awaitingFlip;
    private double _lastHoldKeepalive = double.NegativeInfinity;

    private double? _stateSentAt;
    private string _faultReason = "";
    private bool _recovered;
    private bool _startupFlushed;
    private RunSummary? _activeSummary;

    public StationRunner(
        StationConfig config,
        StationLedger ledger,
        IStationCloud cloud,
        IStationPrinter? printer = null,
        Func<StationLedger, string, StationConfig, int, string>? renderer = null,
        TimeProvider? clock = null,
        IStationLog? log = null,
        double keepaliveInterval = 45.0,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
        _cloud = cloud ?? throw new ArgumentNullException(nameof(cloud));
        _printer = printer;
        _renderer = renderer;
        _clock = clock ?? TimeProvider.System;
        _log = log ?? NullStationLog.Instance;
        _keepaliveInterval = Math.Max(0.05, keepaliveInterval);
        _delay = delay ?? ((span, token) => Task.Delay(span, token));
    }

    public StationConfig Config => _config;

    public StationLedger Ledger => _ledger;

    public IStationCloud Cloud => _cloud;

    public bool Faulted => _faultReason.Length > 0;

    public string FaultReason => _faultReason;

    public bool AwaitingFlip => _awaitingFlip is not null;

    public AwaitingFlipInfo? AwaitingFlipInfo
    {
        get
        {
            var state = _awaitingFlip;
            if (state is null)
            {
                return null;
            }
            return new Hn.Station.AwaitingFlipInfo(
                state.Task.BatchId,
                state.Task.TaskId,
                state.Task.OrderId,
                state.Task.FileName,
                state.Sheets,
                state.TotalPages,
                state.EffectivePages,
                state.DryRun,
                state.EnteredAt);
        }
    }

    public IReadOnlyList<IncomingTask> HeldTasks => _heldStart.Values.ToList();

    private string FaultPath => Path.Combine(Config.DataDirPath, "FAULT");

    // ------------------------------------------------------------------ 时间 / 配置

    private double NowEpochSeconds() => _clock.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    private double NowMonotonic() => _clock.GetTimestamp() / (double)_clock.TimestampFrequency;

    private string EffectiveDuplexCap()
    {
        var raw = "";
        if (_cloudCaps.TryGetPropertyValue("duplex", out var node) && StationJson.IsTruthy(node))
        {
            raw = StationJson.Str(node);
        }
        if (string.IsNullOrEmpty(raw))
        {
            raw = Config.DuplexMode ?? "";
        }
        if (string.IsNullOrEmpty(raw))
        {
            raw = "none";
        }
        raw = raw.Trim().ToLowerInvariant();
        return raw is "none" or "auto" or "manual" ? raw : "none";
    }

    private bool EffectiveAutoStart()
    {
        if (_cloudCaps.TryGetPropertyValue("auto_start", out var node) && node is JsonValue value &&
            (value.GetValueKind() == System.Text.Json.JsonValueKind.True ||
             value.GetValueKind() == System.Text.Json.JsonValueKind.False))
        {
            return value.GetValueKind() == System.Text.Json.JsonValueKind.True;
        }
        return Config.AutoStart;
    }

    private void MaybeReloadPolicyConfig()
    {
        var path = (Config.ConfigPath ?? "").Trim();
        if (path.Length == 0)
        {
            return;
        }
        DateTime mtime;
        try
        {
            if (!File.Exists(path))
            {
                return;
            }
            mtime = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            return;
        }
        if (_configMtime is not null && mtime <= _configMtime.Value)
        {
            return;
        }
        _configMtime = mtime;
        try
        {
            var fresh = StationConfig.Load(path);
            Config.DuplexMode = fresh.DuplexMode;
            Config.AutoStart = fresh.AutoStart;
            Config.SecondRotate180 = fresh.SecondRotate180;
        }
        catch (Exception ex)
        {
            _log.Warning("热加载配置失败（保留旧值）：" + ex.Message);
        }
    }

    // ------------------------------------------------------------------ 心跳 / FAULT

    private void TouchAlive()
    {
        try
        {
            var text = NowEpochSeconds().ToString("F3", CultureInfo.InvariantCulture) + "\n";
            File.WriteAllText(Path.Combine(Config.DataDirPath, "station.alive"), text, Utf8NoBom);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException or DirectoryNotFoundException)
        {
            _log.Debug("写 station.alive 失败：" + ex.Message);
        }
    }

    private void LoadFaultFlag()
    {
        var previous = _faultReason;
        string text;
        try
        {
            text = File.ReadAllText(FaultPath, Encoding.UTF8).Trim();
        }
        catch (FileNotFoundException)
        {
            text = "";
        }
        catch (DirectoryNotFoundException)
        {
            text = "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            text = "无法读取 FAULT 标记：" + ex.Message;
        }
        _faultReason = StationJson.TruncateRunes(text, 400);
        if (previous.Length > 0 && _faultReason.Length == 0)
        {
            // 人工清掉 FAULT：下次心跳立刻把云端站点状态改回 online。
            _stateSentAt = null;
        }
    }

    private void WriteFault(string reason, IncomingTask? task = null)
    {
        var text = string.IsNullOrEmpty(reason) ? "打印级失败，待人工处理" : reason;
        if (task is not null && !string.IsNullOrEmpty(task.FileName))
        {
            text = text.Replace(task.FileName, "[file]", StringComparison.Ordinal);
        }
        text = StationJson.TruncateRunes(text, 400);
        _faultReason = text;
        _stateSentAt = null;
        try
        {
            Directory.CreateDirectory(Config.DataDirPath);
            var tmp = Path.Combine(Config.DataDirPath, "FAULT.tmp");
            var bytes = Utf8NoBom.GetBytes(text + "\n");
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, FaultPath, overwrite: true);
            _log.Error($"站点进入 fault：{text}（处理完打印队列/出纸槽后删除 {FaultPath}）");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                       or NotSupportedException)
        {
            _log.Error("写入 FAULT 标记失败（仍在本进程停领单）：" + ex.Message);
        }
    }

    private async Task<bool> SendStationStateNowCoreAsync(CancellationToken ct)
    {
        var data = new JsonObject { ["paused"] = false };
        if (_faultReason.Length > 0)
        {
            data = new JsonObject
            {
                ["paused"] = true,
                ["reason"] = StationJson.TruncateRunes(_faultReason, 200),
            };
        }
        var message = ProtocolMessages.BuildPush(
            StationEvents.StationState, data, stationId: Config.StationId);
        try
        {
            await Cloud.SendNowAsync(message, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _log.Warning("站点状态心跳发送失败：" + ex.Message);
            return false;
        }
    }

    public Task<bool> SendStationStateNowAsync(CancellationToken ct = default)
        => SendStationStateNowCoreAsync(ct);

    private async Task MaybeStationStateAsync(CancellationToken ct)
    {
        if (Config.DryRun)
        {
            return;
        }
        var now = NowMonotonic();
        if (_stateSentAt.HasValue &&
            now - _stateSentAt.Value < StationProtocol.HeartbeatInterval)
        {
            return;
        }
        if (await SendStationStateNowCoreAsync(ct).ConfigureAwait(false))
        {
            _stateSentAt = now;
        }
    }

    // ------------------------------------------------------------------ 快照 / 补救台账

    private void SaveHeldTasksSnapshot()
    {
        try
        {
            Directory.CreateDirectory(Config.DataDirPath);
            var items = new JsonArray();
            foreach (var task in _heldStart.Values)
            {
                items.Add(new JsonObject
                {
                    ["task_id"] = task.TaskId,
                    ["order_id"] = task.OrderId,
                    ["batch_id"] = task.BatchId,
                    ["file_name"] = task.FileName,
                    ["copies"] = task.Copies,
                    ["duplex"] = task.Duplex,
                });
            }
            WriteJsonAtomic(Path.Combine(Config.DataDirPath, "held_tasks.json"), items);
        }
        catch (Exception ex)
        {
            _log.Debug("写 held_tasks.json 失败：" + ex.Message);
        }
    }

    private void RecordRemedyPending(FlipState state, string reason)
    {
        try
        {
            Directory.CreateDirectory(Config.DataDirPath);
            var path = Path.Combine(Config.DataDirPath, "remedy_pending.json");
            var items = new JsonArray();
            try
            {
                if (File.Exists(path))
                {
                    var raw = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8));
                    if (raw is JsonArray existing)
                    {
                        foreach (var item in existing)
                        {
                            items.Add(item?.DeepClone());
                        }
                    }
                }
            }
            catch (Exception)
            {
                items = new JsonArray();
            }

            var createdAt = _clock.GetLocalNow().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            items.Add(new JsonObject
            {
                ["batch_id"] = state.Task.BatchId,
                ["task_id"] = state.Task.TaskId,
                ["order_id"] = state.Task.OrderId,
                ["file_name"] = state.Task.FileName,
                ["sheets"] = state.Sheets,
                ["reason"] = StationJson.TruncateRunes(reason, 240),
                ["created_at"] = createdAt,
            });

            var trimmed = new JsonArray();
            var start = Math.Max(0, items.Count - 200);
            for (var i = start; i < items.Count; i++)
            {
                trimmed.Add(items[i]?.DeepClone());
            }
            WriteJsonAtomic(path, trimmed);
        }
        catch (Exception ex)
        {
            _log.Debug("写 remedy_pending.json 失败：" + ex.Message);
        }
    }

    private static void WriteJsonAtomic(string path, JsonNode value)
    {
        var options = new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        var json = value.ToJsonString(options);
        var tmp = path + ".tmp";
        var bytes = Utf8NoBom.GetBytes(json);
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    // ------------------------------------------------------------------ 审批令牌 / 人工起打

    private void PruneApprovedStart()
    {
        var now = NowMonotonic();
        _approvedStart.RemoveAll(item => item.ExpiresAt <= now);
    }

    private ApprovedStart? PopApprovedStart(IncomingTask task)
    {
        PruneApprovedStart();
        for (var i = 0; i < _approvedStart.Count; i++)
        {
            var item = _approvedStart[i];
            var tidMatch = item.TaskId.Length > 0 && item.TaskId == task.TaskId;
            var oidMatch = item.OrderId.Length > 0 && item.OrderId == task.OrderId;
            if (tidMatch || oidMatch)
            {
                _approvedStart.RemoveAt(i);
                return item;
            }
        }
        return null;
    }

    private async Task PulseWaitingKeepaliveAsync(CancellationToken ct)
    {
        var now = NowMonotonic();
        if (now - _lastHoldKeepalive < Math.Min(_keepaliveInterval, 20.0))
        {
            return;
        }
        _lastHoldKeepalive = now;
        var targets = new List<IncomingTask>();
        if (_awaitingFlip is not null)
        {
            targets.Add(_awaitingFlip.Task);
        }
        targets.AddRange(_heldStart.Values);
        foreach (var task in targets)
        {
            try
            {
                var message = ProtocolMessages.BuildPush(
                    StationEvents.PrintKeepalive,
                    new JsonObject { ["task_id"] = StationJson.TaskIdForReport(task.TaskId) },
                    batchId: task.BatchId,
                    stationId: Config.StationId);
                await Cloud.SendNowAsync(message, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warning("等待态 keepalive 发送失败：" + ex.Message);
            }
        }
        if (targets.Count > 0)
        {
            await SendStationStateNowCoreAsync(ct).ConfigureAwait(false);
        }
    }

    // ------------------------------------------------------------------ 保活打印

    private async Task PulsePrintAsync(IncomingTask task)
    {
        TouchAlive();
        try
        {
            var message = ProtocolMessages.BuildPush(
                StationEvents.PrintKeepalive,
                new JsonObject { ["task_id"] = StationJson.TaskIdForReport(task.TaskId) },
                batchId: task.BatchId,
                stationId: Config.StationId);
            await Cloud.SendNowAsync(message, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning("print_keepalive 发送失败：" + ex.Message);
        }
        await SendStationStateNowCoreAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task<StationPrintResult> PrintWithKeepaliveAsync(
        IncomingTask task, Func<Task<StationPrintResult>> action)
    {
        await PulsePrintAsync(task).ConfigureAwait(false);
        using var cts = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(_keepaliveInterval), cts.Token).ConfigureAwait(false);
                    await PulsePrintAsync(task).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // 正常停止
            }
            catch (Exception ex)
            {
                _log.Warning("keepalive 循环异常：" + ex.Message);
            }
        });
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            cts.Cancel();
            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _log.Warning("keepalive 循环未在 2s 内退出");
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private IStationPrinter EnsurePrinter()
    {
        if (_printer is not null)
        {
            return _printer;
        }
        var created = new RealStationPrinter(Config.PrinterName, Config.Paper);
        _printer = created;
        _ownsPrinter = true;
        return created;
    }

    // ------------------------------------------------------------------ 指令

    private async Task AckAsync(string cmdId, bool ok, string message, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(cmdId))
        {
            return;
        }
        try
        {
            await Cloud.AckCommandAsync(cmdId, ok, message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"指令回执发送失败（{cmdId}）：{ex.Message}");
        }
    }

    private async Task ConsumeCommandsAsync(RunSummary summary, CancellationToken ct)
    {
        IReadOnlyList<JsonObject> commands;
        try
        {
            commands = await Cloud.PollCommandsAsync(20, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning("拉取控制指令失败：" + ex.Message);
            return;
        }
        if (commands is null || commands.Count == 0)
        {
            return;
        }

        foreach (var cmdObj in commands)
        {
            if (cmdObj is null)
            {
                continue;
            }
            var cid = StationJson.Str(StationJson.Prop(cmdObj, "cmd_id"));
            var cmd = StationJson.Str(StationJson.Prop(cmdObj, "command")).Trim().ToLowerInvariant();
            var cTid = StationJson.Str(StationJson.Prop(cmdObj, "task_id"));
            var cOid = StationJson.Str(StationJson.Prop(cmdObj, "order_id"));
            var cBid = StationJson.Str(StationJson.Prop(cmdObj, "batch_id"));
            if (cTid == "0") cTid = "";
            if (cOid == "0") cOid = "";

            if (cmd == "flip_confirm" || cmd == "confirm_flip")
            {
                var state = _awaitingFlip;
                if (state is null)
                {
                    await AckAsync(cid, false, "当前没有等待翻纸的批次", ct).ConfigureAwait(false);
                    continue;
                }
                if (cBid.Length > 0 && cBid != state.Task.BatchId)
                {
                    await AckAsync(cid, false, "批次号不匹配", ct).ConfigureAwait(false);
                    continue;
                }
                if (cTid.Length > 0 && cTid != state.Task.TaskId)
                {
                    await AckAsync(cid, false, "任务号不匹配", ct).ConfigureAwait(false);
                    continue;
                }
                await AckAsync(cid, true, "已收到翻纸确认，开始第 2 趟", ct).ConfigureAwait(false);
                var outcome = await CompleteManualPass2Async(state, ct).ConfigureAwait(false);
                summary.Outcomes.Add(outcome);
                if (outcome.Action == "printed")
                {
                    summary.Printed++;
                }
                else if (outcome.Action == "failed")
                {
                    summary.Failed++;
                }
                continue;
            }

            if (cmd == "flip_skip")
            {
                var state = _awaitingFlip;
                if (state is null)
                {
                    await AckAsync(cid, false, "当前没有等待翻纸的批次", ct).ConfigureAwait(false);
                    continue;
                }
                if (cBid.Length > 0 && cBid != state.Task.BatchId)
                {
                    await AckAsync(cid, false, "批次号不匹配", ct).ConfigureAwait(false);
                    continue;
                }
                var reason = "";
                if (StationJson.Prop(cmdObj, "payload") is JsonObject payload)
                {
                    var reasonNode = StationJson.Prop(payload, "reason");
                    if (StationJson.IsTruthy(reasonNode))
                    {
                        reason = StationJson.Str(reasonNode);
                    }
                }
                if (reason.Length == 0)
                {
                    reason = "操作员跳过第 2 趟";
                }
                var outcome = await SkipManualPass2Async(state, reason, ct).ConfigureAwait(false);
                summary.Outcomes.Add(outcome);
                summary.Skipped++;
                await AckAsync(cid, true, "已跳过第 2 趟，记入半成品补救（不判失败）", ct)
                    .ConfigureAwait(false);
                continue;
            }

            if (cmd == "start_print")
            {
                string? matchedKey = null;
                foreach (var entry in _heldStart)
                {
                    var t = entry.Value;
                    if ((cTid.Length > 0 && cTid == t.TaskId) ||
                        (cOid.Length > 0 && cOid == t.OrderId))
                    {
                        matchedKey = entry.Key;
                        break;
                    }
                }
                if (matchedKey is not null)
                {
                    var task = _heldStart[matchedKey];
                    _heldStart.Remove(matchedKey);
                    SaveHeldTasksSnapshot();
                    await AckAsync(cid, true, "已收到开始出纸指令，立即执行", ct).ConfigureAwait(false);
                    var outcome = await ExecuteTaskAsync(task, ct).ConfigureAwait(false);
                    summary.Outcomes.Add(outcome);
                    CountOutcome(summary, outcome.Action);
                }
                else
                {
                    // 任务仍在云端 queued：登记放行令牌，紧接着由本轮 pull 拉出并开打。
                    int ttl;
                    var ttlNode = StationJson.Prop(cmdObj, "ttl_seconds");
                    if (!StationJson.IsTruthy(ttlNode))
                    {
                        ttl = 120;
                    }
                    else
                    {
                        var parsed = StationJson.ToPythonInt(ttlNode, 120);
                        ttl = parsed > int.MaxValue ? int.MaxValue : parsed < int.MinValue ? int.MinValue : (int)parsed;
                    }
                    ttl = Math.Max(30, ttl);
                    _approvedStart.Add(new ApprovedStart
                    {
                        TaskId = cTid,
                        OrderId = cOid,
                        CmdId = cid,
                        ExpiresAt = NowMonotonic() + ttl,
                    });
                }
                continue;
            }

            if (cmd is "pause" or "resume")
            {
                var message = cmd == "pause" ? "已同步暂停状态" : "已同步恢复状态";
                await AckAsync(cid, true, message, ct).ConfigureAwait(false);
                continue;
            }
            // 其他指令忽略（不 ACK）。
        }
    }

    private static void CountOutcome(RunSummary summary, string action)
    {
        switch (action)
        {
            case "printed":
                summary.Printed++;
                break;
            case "skip":
            case "unsupported":
                summary.Skipped++;
                break;
            case "repaired":
                summary.Repaired++;
                break;
            case "failed":
                summary.Failed++;
                break;
        }
    }

    // ------------------------------------------------------------------ 一轮

    public async Task<RunSummary> RunOnceAsync(bool flushForce = true, CancellationToken ct = default)
    {
        var summary = new RunSummary();
        var previousSummary = _activeSummary;
        _activeSummary = summary;
        try
        {
        Config.EnsureDirs();
        MaybeReloadPolicyConfig();
        TouchAlive();
        RecoverUnfinishedOnce();

        LoadFaultFlag();
        if (!Config.DryRun)
        {
            await MaybeStationStateAsync(ct).ConfigureAwait(false);
        }
        if (_faultReason.Length > 0)
        {
            summary.PullError = "站点处于 fault，已停止领单：" + _faultReason;
            _log.Error($"{summary.PullError}（处理完成后删除 {FaultPath} 并重启任务）");
            return summary;
        }

        var flush = await TryFlushAsync(flushForce, ct).ConfigureAwait(false);
        summary.ReportsSent += flush.Sent;
        summary.ReportsPending = flush.Pending;
        if (!string.IsNullOrEmpty(flush.LastError))
        {
            _log.Warning("启动补发失败：" + flush.LastError);
        }

        await ConsumeCommandsAsync(summary, ct).ConfigureAwait(false);
        if (_faultReason.Length > 0)
        {
            var tail = await TryFlushAsync(false, ct).ConfigureAwait(false);
            summary.ReportsSent += tail.Sent;
            summary.ReportsPending = tail.Pending;
            return summary;
        }

        if (_awaitingFlip is not null)
        {
            await PulseWaitingKeepaliveAsync(ct).ConfigureAwait(false);
            var tail = await TryFlushAsync(false, ct).ConfigureAwait(false);
            summary.ReportsSent += tail.Sent;
            summary.ReportsPending = tail.Pending;
            return summary;
        }

        if (_heldStart.Count > 0)
        {
            await PulseWaitingKeepaliveAsync(ct).ConfigureAwait(false);
        }

        PruneApprovedStart();
        if (!EffectiveAutoStart() && _approvedStart.Count == 0)
        {
            var tail = await TryFlushAsync(false, ct).ConfigureAwait(false);
            summary.ReportsSent += tail.Sent;
            summary.ReportsPending = tail.Pending;
            return summary;
        }

        CloudPullResult pull;
        try
        {
            pull = await Cloud.PullAsync(null, ct).ConfigureAwait(false);
        }
        catch (CloudException ex)
        {
            summary.PullError = ex.Message;
            _log.Warning("拉单失败：" + ex.Message);
            return summary;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            summary.PullError = ex.Message;
            _log.Warning("拉单失败：" + ex.Message);
            return summary;
        }

        if (pull.StationCapabilities is JsonObject caps)
        {
            _cloudCaps.Clear();
            foreach (var kv in caps)
            {
                _cloudCaps[kv.Key] = kv.Value?.DeepClone();
            }
        }

        var orders = pull.Orders ?? Array.Empty<JsonObject>();
        summary.Polled = orders.Count;
        if (!pull.TakeOrders)
        {
            _log.Warning("云端 take_orders=false，本轮不领单");
            return summary;
        }

        foreach (var order in orders)
        {
            IncomingTask task;
            try
            {
                task = IncomingTask.FromOrder(order, Config.StationId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                summary.Failed++;
                summary.Outcomes.Add(new OrderOutcome("", "invalid", ex.Message));
                _log.Error("任务字段非法：" + ex.Message);
                continue;
            }

            OrderOutcome outcome;
            try
            {
                outcome = await ProcessTaskAsync(task, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Error($"处理任务 {task.TaskId} 异常：{ex.GetType().Name}: {ex.Message}");
                outcome = new OrderOutcome(
                    task.BatchId, "failed", $"处理异常：{ex.GetType().Name}: {ex.Message}");
            }
            summary.Outcomes.Add(outcome);
            CountOutcome(summary, outcome.Action);
            if (_faultReason.Length > 0 || _awaitingFlip is not null)
            {
                break;
            }
        }

        var endFlush = await TryFlushAsync(false, ct).ConfigureAwait(false);
        summary.ReportsSent += endFlush.Sent;
        summary.ReportsPending = endFlush.Pending;
        return summary;
        }
        finally
        {
            _activeSummary = previousSummary;
        }
    }

    public RunSummary RunOnce(bool flushForce = true)
        => RunOnceAsync(flushForce, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<int> RunForeverAsync(CancellationToken ct = default, int? maxRounds = null)
    {
        var state = new RetryState(RetryPolicy.PullBackoff);
        var rounds = 0;
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }
            RunSummary summary;
            try
            {
                summary = await RunOnceAsync(flushForce: !_startupFlushed, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            _startupFlushed = true;
            rounds++;

            double wait;
            if (!string.IsNullOrEmpty(summary.PullError))
            {
                var recorded = state.RecordFailure();
                wait = recorded ?? RetryPolicy.PullBackoff.MaxDelay;
            }
            else
            {
                state.Reset();
                wait = Config.PollIntervalSeconds;
            }

            if (maxRounds.HasValue && rounds >= maxRounds.Value)
            {
                break;
            }
            try
            {
                await _delay(TimeSpan.FromSeconds(Math.Max(0.05, wait)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        return rounds;
    }

    public int RunForever(CancellationToken ct = default, int? maxRounds = null)
        => RunForeverAsync(ct, maxRounds).GetAwaiter().GetResult();

    // ------------------------------------------------------------------ 恢复

    private void RecoverUnfinishedOnce()
    {
        if (_recovered)
        {
            return;
        }
        _recovered = true;
        IReadOnlyList<BatchRecord> unfinished;
        try
        {
            unfinished = Ledger.UnfinishedBatches();
        }
        catch (LedgerException ex)
        {
            _log.Error("读取未完成批次失败：" + ex.Message);
            return;
        }
        var abortedIds = new List<string>();
        foreach (var record in unfinished)
        {
            var reason = $"重启恢复：批次停在 {record.Stage}，按设计 §6.5 不自动重打，标记 aborted 等人工";
            try
            {
                Ledger.MarkAborted(record.BatchId, reason);
            }
            catch (LedgerException ex)
            {
                _log.Error($"恢复批次 {record.BatchId} 失败：{ex.Message}");
                continue;
            }
            _log.Warning($"恢复：{record.BatchId} -> aborted（原状态 {record.Stage}；{reason}）");
            abortedIds.Add(record.BatchId);
        }
        if (abortedIds.Count > 0 && !Config.DryRun)
        {
            var listed = string.Join(",", abortedIds.Take(4));
            WriteFault(
                $"重启恢复发现 {abortedIds.Count} 个未完成批次已 aborted（{listed}），需人工核对打印机/出纸槽");
        }
    }

    // ------------------------------------------------------------------ 单任务分发

    private async Task<OrderOutcome> ProcessTaskAsync(IncomingTask task, CancellationToken ct)
    {
        BatchRecord? record;
        try
        {
            record = Ledger.GetBatch(task.BatchId);
        }
        catch (LedgerException ex)
        {
            _log.Error($"批次 {task.BatchId} 账本查询失败：{ex.Message}");
            return new OrderOutcome(task.BatchId, "failed", "账本查询失败：" + ex.Message);
        }

        if (record is not null)
        {
            if (record.Stage == StationBatchStages.Done)
            {
                return await HandleDoneAsync(record, task, ct).ConfigureAwait(false);
            }
            if (record.Stage == StationBatchStages.Aborted)
            {
                return new OrderOutcome(task.BatchId, "skip", "账本 aborted，不自动重打");
            }
            if (record.Stage == StationBatchStages.AwaitingFlip)
            {
                return new OrderOutcome(task.BatchId, "awaiting_flip", "批次等待人工翻纸确认第 2 趟");
            }
            return new OrderOutcome(task.BatchId, "skip", $"账本停在 {record.Stage}，等人工处理");
        }

        var duplexCap = EffectiveDuplexCap();
        if (task.WantsDuplex && duplexCap == "none")
        {
            return new OrderOutcome(
                task.BatchId, "unsupported", $"方案 S 不接双面单（duplex={task.Duplex}）");
        }

        var needsManualStart = !EffectiveAutoStart() ||
                               (task.Source == "local" && !task.AutoPrint);
        if (needsManualStart)
        {
            var approved = PopApprovedStart(task);
            if (approved is null)
            {
                _heldStart[task.TaskId] = task;
                SaveHeldTasksSnapshot();
                _log.Info($"任务 {task.TaskId}（订单 {task.OrderId}）等待人工点击「开始出纸」");
                return new OrderOutcome(
                    task.BatchId, "awaiting_start", "等待主机或手机端点击「开始出纸」");
            }
            if (!string.IsNullOrEmpty(approved.CmdId))
            {
                await AckAsync(approved.CmdId, true, "已放行开始出纸", ct).ConfigureAwait(false);
            }
        }

        return await ExecuteTaskAsync(task, ct).ConfigureAwait(false);
    }

    private async Task<OrderOutcome> ExecuteTaskAsync(IncomingTask task, CancellationToken ct)
    {
        if (!Config.DryRun)
        {
            return await ProcessRealTaskAsync(task, ct).ConfigureAwait(false);
        }
        return await ExecuteDryTaskAsync(task, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Dry-run

    private PrintPlan BuildDryManualPlan(IncomingTask task, int pages)
    {
        var secondRotate = Config.SecondRotate180;
        var pageList = Enumerable.Range(1, Math.Max(1, pages)).ToList();
        IReadOnlySet<int>? simplex = null;
        if (!Hn.Core.Printing.NupLayout.Applies(task.FileName) &&
            !string.IsNullOrWhiteSpace(task.SimplexPages))
        {
            simplex = PageRange.SimplexPageSet(task.PageRange, pages, task.SimplexPages);
        }
        var filePlans = ManualDuplexPlanner.FilePlansForPages(
            task.FileName,
            pageList,
            duplex: true,
            simplexPages: simplex,
            secondRotate: ManualDuplexPlanner.RotateSecondFor(secondRotate, task.DuplexMode),
            colorMode: task.ColorMode);
        return ManualDuplexPlanner.PlanPasses(
            filePlans,
            copies: Math.Max(1, task.Copies),
            secondRotate180: secondRotate,
            collate: task.Collate);
    }

    private string Render(string batchId, int pages)
    {
        if (_renderer is not null)
        {
            return _renderer(Ledger, batchId, Config, pages);
        }
        return DryRunPdf.RenderBatch(
            Ledger, batchId, Config.DataDirPath, pages, title: "T3 dry-run");
    }

    private async Task<OrderOutcome> ExecuteDryTaskAsync(IncomingTask task, CancellationToken ct)
    {
        var pages = Math.Max(1, task.Pages);
        var duplexCap = EffectiveDuplexCap();
        var effectiveDuplex = task.WantsDuplex && pages > 1;
        var useManual = effectiveDuplex && duplexCap == "manual";
        var useAuto = effectiveDuplex && duplexCap == "auto";
        var copies = Math.Max(1, task.Copies);
        PrintPlan? plan = null;
        int sheets;
        string note;
        if (useManual)
        {
            plan = BuildDryManualPlan(task, pages);
            sheets = plan.SheetCount;
            note = $"演练手动双面：{pages} 页 × {copies} 份 = {sheets} 张";
        }
        else if (useAuto)
        {
            sheets = ((pages + 1) / 2) * copies;
            note = $"演练自动双面：{pages} 页 × {copies} 份 = {sheets} 张";
        }
        else
        {
            sheets = Math.Max(1, task.Pages) * Math.Max(1, task.Copies);
            note = task.Pages > 0 ? "T3 dry-run；页数来自任务字段" : "T3 dry-run；页数缺失按 1 页";
        }

        string path = "";
        try
        {
            var (record, _) = Ledger.BeginBatch(
                task.BatchId,
                orderId: task.OrderId,
                taskIds: new[] { task.TaskId },
                expectedSheets: sheets,
                pageCount: pages,
                note: note);
            if (record.Stage == StationBatchStages.Aborted)
            {
                return new OrderOutcome(task.BatchId, "skip", "账本 aborted，不自动重打");
            }
            if (Ledger.IsPrinted(task.BatchId))
            {
                return await HandleDoneAsync(record, task, ct).ConfigureAwait(false);
            }
            Ledger.SetStage(task.BatchId, StationBatchStages.PrintingPass1);
            try
            {
                path = Render(task.BatchId, pages);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return await FailDryAsync(task, $"dry-run 渲染失败：{ex.Message}", ct).ConfigureAwait(false);
            }

            if (useManual)
            {
                var state = new FlipState
                {
                    Task = task,
                    PdfPath = path,
                    Plan = plan,
                    TotalPages = pages,
                    EffectivePages = pages,
                    Sheets = sheets,
                    SecondRotate180 = Config.SecondRotate180,
                    DryRun = true,
                    Options = null,
                    EnteredAt = NowEpochSeconds(),
                };
                return await EnterAwaitingFlipAsync(state, ct).ConfigureAwait(false);
            }

            var success = SuccessMessage(
                task, pages, sheets, dryRun: true, effectiveDuplex: useAuto ? "on" : "off");
            Ledger.FinishSuccess(task.BatchId, path, pages, sheets, success, note);
        }
        catch (LedgerException ex)
        {
            _log.Error($"批次 {task.BatchId} 账本失败：{ex.Message}");
            try
            {
                if (Ledger.GetBatch(task.BatchId) is not null)
                {
                    Ledger.MarkAborted(task.BatchId, "账本失败：" + ex.Message);
                }
            }
            catch (LedgerException)
            {
                // 账本已不可用：保留原始异常信息
            }
            return new OrderOutcome(task.BatchId, "failed", ex.Message);
        }

        var flush = await FlushAndAccountAsync(false, ct).ConfigureAwait(false);
        return new OrderOutcome(
            task.BatchId,
            "printed",
            $"dry-run {pages} 页 -> {path}",
            flush.Sent > 0 && flush.Pending == 0);
    }

    private async Task<OrderOutcome> FailDryAsync(IncomingTask task, string reason, CancellationToken ct)
    {
        var message = ProtocolMessages.BuildPush(
            StationEvents.PrintFail,
            new JsonObject
            {
                ["task_id"] = StationJson.TaskIdForReport(task.TaskId),
                ["batch_id"] = task.BatchId,
                ["code"] = "DRYRUN_RENDER_FAILED",
                ["message"] = StationJson.TruncateRunes(reason, 300),
            },
            batchId: task.BatchId,
            stationId: Config.StationId);
        try
        {
            Ledger.FinishAborted(task.BatchId, reason, message, note: "T3 dry-run 渲染失败");
        }
        catch (LedgerException ex)
        {
            _log.Error($"批次 {task.BatchId} 记录失败：{ex.Message}");
            return new OrderOutcome(task.BatchId, "failed", $"{reason}；账本：{ex.Message}");
        }
        var flush = await FlushAndAccountAsync(false, ct).ConfigureAwait(false);
        return new OrderOutcome(
            task.BatchId, "failed", reason, flush.Sent > 0 && flush.Pending == 0);
    }

    // ------------------------------------------------------------------ 进入 / 完成 / 跳过等待翻纸

    private async Task<OrderOutcome> EnterAwaitingFlipAsync(FlipState state, CancellationToken ct)
    {
        var task = state.Task;
        var note = $"第 1 趟完成，等待人工翻纸确认第 2 趟（预计 {state.Sheets} 张）";
        Ledger.SetStage(task.BatchId, StationBatchStages.AwaitingFlip, note);
        var pass1Message = ProtocolMessages.BuildPush(
            StationEvents.Pass1Done,
            new JsonObject
            {
                ["task_id"] = StationJson.TaskIdForReport(task.TaskId),
                ["batch_id"] = task.BatchId,
                ["order_id"] = task.OrderId,
                ["sheets_expected"] = state.Sheets,
                ["sheets_counted"] = state.Sheets,
                ["file_name"] = task.FileName,
            },
            batchId: task.BatchId,
            stationId: Config.StationId);
        CloudReportOutcome report;
        try
        {
            report = await Cloud.ReportAsync(pass1Message, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning("pass1_done 上报异常：" + ex.Message);
            report = new CloudReportOutcome(false, false, ex.Message);
        }
        _awaitingFlip = state;
        _lastHoldKeepalive = NowMonotonic();
        return new OrderOutcome(
            task.BatchId,
            "awaiting_flip",
            $"第 1 趟已完成（{state.Sheets} 张），等待主机或手机端点击「继续打第 2 趟」",
            report.Sent);
    }

    private async Task<OrderOutcome> CompleteManualPass2Async(FlipState state, CancellationToken ct)
    {
        var task = state.Task;
        _awaitingFlip = null;
        try
        {
            Ledger.SetStage(
                task.BatchId, StationBatchStages.PrintingPass2, "人工已确认翻纸，正在打第 2 趟");
        }
        catch (LedgerException ex)
        {
            RecordRemedyPending(state, $"第 2 趟状态迁移失败：{ex.Message}");
            return new OrderOutcome(task.BatchId, "failed", ex.Message);
        }

        var pass2Start = ProtocolMessages.BuildPush(
            StationEvents.Pass2Start,
            new JsonObject
            {
                ["task_id"] = StationJson.TaskIdForReport(task.TaskId),
                ["batch_id"] = task.BatchId,
            },
            batchId: task.BatchId,
            stationId: Config.StationId);
        try
        {
            await Cloud.ReportAsync(pass2Start, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning("pass2_start 上报异常：" + ex.Message);
        }

        var outPath = state.PdfPath ?? "";
        bool ok;
        string message;
        if (state.DryRun)
        {
            ok = true;
            message = "dry-run pass2 ok";
        }
        else
        {
            try
            {
                var printer = EnsurePrinter();
                var options = state.Options ?? new StationPrintOptions { Duplex = "on" };
                var result = await PrintWithKeepaliveAsync(
                    task,
                    () => Task.Run(
                        () => printer.PrintPlanPass(
                            outPath, state.Plan!, 2, state.SecondRotate180, options, ct),
                        ct)).ConfigureAwait(false);
                ok = result.Ok;
                message = result.Message ?? "";
            }
            catch (Exception ex)
            {
                ok = false;
                message = $"第 2 趟打印异常：{ex.GetType().Name}: {ex.Message}";
            }
        }

        if (!ok)
        {
            // 硬规矩 13：第 2 趟失败记入半成品补救台账，绝不发 print_fail 诱导整单重打。
            var reason = "第 2 趟打印失败（半成品已进补救台账，禁止自动重打）：" +
                         StationJson.TruncateRunes(message, 220);
            RecordRemedyPending(state, reason);
            WriteFault(
                $"PASS2_REMEDY 批次 {task.BatchId}：{StationJson.TruncateRunes(message, 200)}", task);
            try
            {
                Ledger.MarkAborted(task.BatchId, "[REMEDY_PASS2_FAIL] " + reason);
            }
            catch (LedgerException ex)
            {
                _log.Error($"第 2 趟失败标记 aborted 异常：{ex.Message}");
            }
            return new OrderOutcome(task.BatchId, "failed", reason);
        }

        var success = SuccessMessage(
            task, state.TotalPages, state.Sheets, state.DryRun, effectiveDuplex: "on");
        var note = $"手动双面完成：{state.TotalPages} 页（有效 {state.EffectivePages}）× {task.Copies} 份 = {state.Sheets} 张";
        try
        {
            Ledger.FinishSuccess(task.BatchId, outPath, state.TotalPages, state.Sheets, success, note);
        }
        catch (LedgerException ex)
        {
            RecordRemedyPending(state, "第 2 趟落账失败：" + ex.Message);
            WriteFault($"PASS2 完成落账失败 批次 {task.BatchId}：{ex.Message}", task);
            return new OrderOutcome(task.BatchId, "failed", ex.Message);
        }

        var flush = await FlushAndAccountAsync(false, ct).ConfigureAwait(false);
        return new OrderOutcome(
            task.BatchId,
            "printed",
            $"手动双面两趟完成：{state.Sheets} 张 -> {outPath}",
            flush.Sent > 0 && flush.Pending == 0);
    }

    private async Task<OrderOutcome> SkipManualPass2Async(
        FlipState state, string reason, CancellationToken ct)
    {
        var task = state.Task;
        _awaitingFlip = null;
        var effectiveReason = string.IsNullOrEmpty(reason) ? "操作员跳过第 2 趟" : reason;
        var note = $"[REMEDY_SKIP] {effectiveReason}（已记入半成品补救，未判失败）";
        RecordRemedyPending(state, note);
        try
        {
            Ledger.MarkAborted(task.BatchId, note);
        }
        catch (LedgerException ex)
        {
            _log.Error("跳过第 2 趟落账异常：" + ex.Message);
        }
        return new OrderOutcome(task.BatchId, "skip", note, false);
    }

    // ------------------------------------------------------------------ 真实打印

    private static string SafeSuffix(string? fileName)
    {
        var suffix = Path.GetExtension(fileName ?? "").ToLowerInvariant();
        return RealSuffixes.Contains(suffix) ? suffix : "";
    }

    private static bool IsPartialMessage(string? message)
    {
        var text = (message ?? "").Trim();
        return text.StartsWith("[部分出纸]", StringComparison.Ordinal) ||
               text.StartsWith("[已出纸]", StringComparison.Ordinal);
    }

    private async Task<(string SourcePath, string Suffix, string Md5)> DownloadSourceAsync(
        IncomingTask task, CancellationToken ct)
    {
        var suffix = SafeSuffix(task.FileName);
        if (suffix.Length == 0)
        {
            throw new StationPrintException(
                "UNSUPPORTED_FILE", "不支持或缺少可打印的文件扩展名（文件未进入下载）");
        }
        var expectedMd5 = (task.SourceMd5 ?? "").Trim().ToLowerInvariant();
        if (expectedMd5.Length != 32 || expectedMd5.Any(ch => !Uri.IsHexDigit(ch)))
        {
            throw new StationPrintException(
                "MD5_MISSING", "任务缺少合法的 source_md5，拒绝无校验下载");
        }
        var dest = Path.Combine(Config.FilesDir, expectedMd5 + suffix);
        var expectedSha = string.IsNullOrWhiteSpace(task.SourceSha256)
            ? null
            : task.SourceSha256.Trim().ToLowerInvariant();
        try
        {
            Directory.CreateDirectory(Config.FilesDir);
            await Cloud.DownloadToFileAsync(
                task.DownloadUrl, dest, MaxDownloadBytes, expectedSha, expectedMd5, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (CloudException ex)
        {
            var code = ex.Code is "MD5_MISMATCH" or "SHA256_MISMATCH" ? ex.Code : "DOWNLOAD_FAILED";
            throw new StationPrintException(code, "下载失败：" + ex.Message, ex);
        }
        catch (Exception ex)
        {
            throw new StationPrintException("DOWNLOAD_FAILED", "下载失败：" + ex.Message, ex);
        }
        return (dest, suffix, expectedMd5);
    }

    private StationPrintOptions BuildPrintOptions(
        IncomingTask task, IStationPrinter printer, string md5)
    {
        return new StationPrintOptions
        {
            ColorMode = task.ColorMode,
            PagesPerSheet = task.PagesPerSheet,
            Collate = task.Collate,
            PptOptionsJson = task.PptOptionsJson ?? "{}",
            PageRange = task.PageRange ?? "",
            SimplexPages = task.SimplexPages ?? "",
            UploaderIsAdmin = task.UploaderIsAdmin,
            AllowCloudCom = task.UploaderIsAdmin,
            ImageOrientation = task.ImageOrientation,
            Copies = Math.Clamp(task.Copies, 1, 100),
            DuplexMode = task.DuplexMode,
            Orientation = task.ImageOrientation is "portrait" or "landscape"
                ? task.ImageOrientation
                : "",
            Paper = Config.Paper,
            PrinterName = printer.PrinterName,
            JobName = $"HN station {task.OrderId} {task.TaskId}",
            SourceMd5 = md5,
            FileName = task.FileName ?? "",
        };
    }

    private JsonNode? RawValue(IncomingTask task, string key)
        => task.Raw is not null && task.Raw.TryGetPropertyValue(key, out var node) ? node : null;

    private async Task<OrderOutcome> ProcessRealTaskAsync(IncomingTask task, CancellationToken ct)
    {
        try
        {
            var (record, created) = Ledger.BeginBatch(
                task.BatchId,
                orderId: task.OrderId,
                taskIds: new[] { task.TaskId },
                expectedSheets: 0,
                pageCount: 0,
                note: "T4 真实打印：准备中");
            if (record.Stage == StationBatchStages.Aborted)
            {
                return new OrderOutcome(task.BatchId, "skip", "账本 aborted，不自动重打");
            }
            if (record.Stage == StationBatchStages.Done)
            {
                return await HandleDoneAsync(record, task, ct).ConfigureAwait(false);
            }
            if (!created)
            {
                return new OrderOutcome(
                    task.BatchId, "skip", $"账本停在 {record.Stage}，等人工处理");
            }
        }
        catch (LedgerException ex)
        {
            _log.Error($"批次 {task.BatchId} 账本登记失败：{ex.Message}");
            return new OrderOutcome(
                task.BatchId, "failed", "账本登记失败：" + ex.Message);
        }

        if (StationJson.IsTruthy(RawValue(task, "cover_page")))
        {
            return await FailRealAsync(
                task, "UNSUPPORTED_OPTION", "方案 S 暂不支持首页信息页（cover_page=true）", ct)
                .ConfigureAwait(false);
        }

        IStationPrinter printer;
        StationPrintOptions options;
        StationPreparedPdf prepared;
        string pdfPath = "";
        PrintPlan? plan = null;
        var useManual = false;
        var useAuto = false;
        var secondRotate = Config.SecondRotate180;
        int totalPages = 0;
        int effectivePages = 0;
        int sheets = 0;
        string note = "";
        try
        {
            printer = EnsurePrinter();
            var (sourcePath, suffix, md5) = await DownloadSourceAsync(task, ct).ConfigureAwait(false);
            options = BuildPrintOptions(task, printer, md5);
            pdfPath = suffix == ".pdf"
                ? sourcePath
                : Path.Combine(Config.FilesDir, md5 + ".pdf");
            prepared = printer.PreparePdf(sourcePath, pdfPath, md5, options, ct);
            if (prepared is null)
            {
                throw new StationPrintException("PREPARE_FAILED", "打印准备返回空结果");
            }
            totalPages = prepared.TotalPages;
            if (totalPages <= 0)
            {
                throw new StationPrintException("PDF_INVALID", "PDF 无有效页面");
            }
            var effectiveIndices = prepared.EffectivePageIndices ?? Array.Empty<int>();
            effectivePages = effectiveIndices.Count;
            if (effectivePages == 0)
            {
                throw new StationPrintException("PAGE_RANGE_EMPTY", "页码范围无有效页");
            }
            var duplexCap = EffectiveDuplexCap();
            var effectiveDuplex = task.WantsDuplex && effectivePages > 1;
            useManual = effectiveDuplex && duplexCap == "manual";
            useAuto = effectiveDuplex && duplexCap == "auto";
            var copies = Math.Clamp(task.Copies, 1, 100);
            if (useManual)
            {
                var manualOptions = options with { Duplex = "on" };
                plan = printer.PlanManualDuplex(prepared, manualOptions, secondRotate);
                if (plan is null)
                {
                    throw new StationPrintException("PREPARE_FAILED", "手动双面计划为空");
                }
                options = manualOptions;
                sheets = plan.SheetCount;
                note = $"真机手动双面：有效 {effectivePages} 页 × {copies} 份 = {sheets} 张";
            }
            else if (useAuto)
            {
                if (!prepared.NupApplied && !string.IsNullOrWhiteSpace(task.SimplexPages))
                {
                    var sourcePages = prepared.SourcePageIndices is { Count: > 0 }
                        ? prepared.SourcePageIndices
                        : effectiveIndices;
                    var simplexSet = PageRange.SimplexPageSet(
                        options.PageRange, totalPages, task.SimplexPages);
                    sheets = ManualDuplexPlanner.CountSheets(sourcePages, simplexSet) * copies;
                }
                else
                {
                    sheets = ((effectivePages + 1) / 2) * copies;
                }
                note = $"真机自动双面：有效 {effectivePages} 页 × {copies} 份 = {sheets} 张";
            }
            else
            {
                sheets = effectivePages * copies;
                note = $"T4 单面：有效 {effectivePages} 页 × {copies} 份 = {sheets} 张";
            }
            Ledger.SetPlan(task.BatchId, sheets, totalPages, note);
            Ledger.SetStage(task.BatchId, StationBatchStages.PrintingPass1);
        }
        catch (StationPrintException ex)
        {
            return await FailRealAsync(task, ex.Code, ex.Message, ct).ConfigureAwait(false);
        }
        catch (LedgerException ex)
        {
            return await FailRealAsync(
                task, "LEDGER_FAILED", "账本登记失败：" + ex.Message, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return await FailRealAsync(
                task,
                "PREPARE_FAILED",
                $"打印准备失败：{ex.GetType().Name}: {ex.Message}",
                ct).ConfigureAwait(false);
        }

        if (useManual)
        {
            bool ok;
            string message;
            try
            {
                var result = await PrintWithKeepaliveAsync(
                    task,
                    () => Task.Run(
                        () => printer.PrintPlanPass(
                            prepared.PdfPath, plan!, 1, secondRotate, options, ct),
                        ct)).ConfigureAwait(false);
                ok = result.Ok;
                message = result.Message ?? "";
            }
            catch (Exception ex)
            {
                ok = false;
                message = $"第 1 趟打印异常：{ex.GetType().Name}: {ex.Message}";
            }
            if (!ok)
            {
                var code = IsPartialMessage(message) ? "PARTIAL_PRINT" : "PRINT_FAILED";
                WriteFault(
                    $"{code} 批次 {task.BatchId}：{StationJson.TruncateRunes(message, 220)}", task);
                return await FailRealAsync(
                    task,
                    code,
                    $"第 1 趟打印失败：{StationJson.TruncateRunes(message, 260)}",
                    ct).ConfigureAwait(false);
            }
            try
            {
                var state = new FlipState
                {
                    Task = task,
                    PdfPath = prepared.PdfPath,
                    Plan = plan,
                    TotalPages = totalPages,
                    EffectivePages = effectivePages,
                    Sheets = sheets,
                    SecondRotate180 = secondRotate,
                    DryRun = false,
                    Options = options,
                    EnteredAt = NowEpochSeconds(),
                };
                return await EnterAwaitingFlipAsync(state, ct).ConfigureAwait(false);
            }
            catch (LedgerException ex)
            {
                _log.Error($"批次 {task.BatchId} 第 1 趟完成落账失败（纸可能已出）：{ex.Message}");
                WriteFault(
                    $"完成落账失败（纸可能已出）批次 {task.BatchId}：{ex.Message}", task);
                try
                {
                    Ledger.MarkAborted(
                        task.BatchId, "T4 完成落账失败（纸可能已出，禁止自动重打）：" + ex.Message);
                }
                catch (LedgerException)
                {
                }
                return new OrderOutcome(
                    task.BatchId,
                    "failed",
                    "账本完成写入失败（需人工核对是否已出纸）：" + ex.Message);
            }
        }

        var printOptions = options with { Duplex = useAuto ? "on" : "off" };
        bool printOk;
        string printMessage;
        try
        {
            var result = await PrintWithKeepaliveAsync(
                task,
                () => Task.Run(
                    () => printer.PrintPdf(prepared.PdfPath, prepared, printOptions, ct),
                    ct)).ConfigureAwait(false);
            printOk = result.Ok;
            printMessage = result.Message ?? "";
        }
        catch (Exception ex)
        {
            printOk = false;
            printMessage = $"打印调用异常：{ex.GetType().Name}: {ex.Message}";
        }

        if (!printOk)
        {
            if (IsPartialMessage(printMessage))
            {
                var reason =
                    "打印失败（可能已有部分页面出纸，必须人工核对，禁止自动重打）：" +
                    StationJson.TruncateRunes(printMessage, 220);
                WriteFault(
                    $"PARTIAL_PRINT 批次 {task.BatchId}：{StationJson.TruncateRunes(printMessage, 220)}",
                    task);
                return await FailRealAsync(task, "PARTIAL_PRINT", reason, ct).ConfigureAwait(false);
            }
            WriteFault(
                $"PRINT_FAILED 批次 {task.BatchId}：{StationJson.TruncateRunes(printMessage, 220)}",
                task);
            return await FailRealAsync(
                task,
                "PRINT_FAILED",
                $"打印失败：{StationJson.TruncateRunes(printMessage, 260)}",
                ct).ConfigureAwait(false);
        }

        var effectiveDuplexText = useAuto ? "on" : "off";
        var success = SuccessMessage(
            task, totalPages, sheets, dryRun: false, effectiveDuplex: effectiveDuplexText);
        var modeLabel = useAuto ? "自动双面" : "单面";
        var copiesClamped = Math.Clamp(task.Copies, 1, 100);
        var successNote =
            $"T4 {modeLabel}：{totalPages} 页（有效 {effectivePages}）× {copiesClamped} 份 = {sheets} 张";
        try
        {
            Ledger.FinishSuccess(
                task.BatchId, prepared.PdfPath, totalPages, sheets, success, successNote);
        }
        catch (LedgerException ex)
        {
            // 纸可能已经出来了：绝不能再写 print_fail 诱导云端重打。
            _log.Error($"批次 {task.BatchId} 完成写入失败（纸可能已出）：{ex.Message}");
            WriteFault(
                $"完成落账失败（纸可能已出）批次 {task.BatchId}：{ex.Message}", task);
            try
            {
                Ledger.MarkAborted(
                    task.BatchId, "T4 完成落账失败（纸可能已出，禁止自动重打）：" + ex.Message);
            }
            catch (LedgerException)
            {
            }
            return new OrderOutcome(
                task.BatchId,
                "failed",
                "账本完成写入失败（需人工核对是否已出纸）：" + ex.Message);
        }

        var flush = await FlushAndAccountAsync(false, ct).ConfigureAwait(false);
        return new OrderOutcome(
            task.BatchId,
            "printed",
            $"真机{modeLabel}：{totalPages} 页（有效 {effectivePages}）× {copiesClamped} 份 = {sheets} 张 -> {prepared.PdfPath}",
            flush.Sent > 0 && flush.Pending == 0);
    }

    // ------------------------------------------------------------------ 失败 / DONE

    private async Task<OrderOutcome> FailRealAsync(
        IncomingTask task, string code, string reason, CancellationToken ct)
    {
        var text = string.IsNullOrEmpty(reason) ? "未知错误" : reason;
        var codeText = StationJson.TruncateRunes($"{code}: {text}", 180);
        var message = ProtocolMessages.BuildPush(
            StationEvents.PrintFail,
            new JsonObject
            {
                ["task_id"] = StationJson.TaskIdForReport(task.TaskId),
                ["batch_id"] = task.BatchId,
                ["order_id"] = task.OrderId,
                ["code"] = codeText,
                ["message"] = StationJson.TruncateRunes(text, 300),
            },
            batchId: task.BatchId,
            stationId: Config.StationId);
        try
        {
            Ledger.FinishAborted(task.BatchId, text, message, note: codeText);
        }
        catch (LedgerException ex)
        {
            _log.Error($"批次 {task.BatchId} 失败落账失败：{ex.Message}");
            return new OrderOutcome(
                task.BatchId,
                "failed",
                $"{StationJson.TruncateRunes(text, 240)}；账本：{ex.Message}");
        }
        var flush = await FlushAndAccountAsync(false, ct).ConfigureAwait(false);
        return new OrderOutcome(
            task.BatchId,
            "failed",
            StationJson.TruncateRunes(text, 300),
            flush.Sent > 0 && flush.Pending == 0);
    }

    private async Task<OrderOutcome> HandleDoneAsync(
        BatchRecord record, IncomingTask task, CancellationToken ct)
    {
        var state = Ledger.PrintSuccessState(record.BatchId);
        if (state == "sent")
        {
            return new OrderOutcome(
                record.BatchId,
                "skip",
                "账本 DONE 且 print_success 已发送，重启不重复出纸");
        }
        if (state == "pending")
        {
            var flush = await FlushAndAccountAsync(true, ct).ConfigureAwait(false);
            return new OrderOutcome(
                record.BatchId,
                "repaired",
                "账本 DONE，补发 print_success（pending）",
                flush.Sent > 0 && flush.Pending == 0);
        }

        // state == missing：DONE 但回执丢了（只可能来自账本修复），补建一条同批次回执。
        var pages = record.PageCount > 0 ? record.PageCount : 1;
        int? sheets = null;
        if (!Config.DryRun)
        {
            sheets = record.CountedSheets > 0 ? record.CountedSheets : task.ExpectedSheets;
        }
        var message = SuccessMessage(
            task, pages, sheets, dryRun: Config.DryRun, effectiveDuplex: "off");
        try
        {
            Ledger.EnqueueOutbox(message, nextAttemptAt: 0.0);
        }
        catch (LedgerException ex)
        {
            return new OrderOutcome(record.BatchId, "failed", ex.Message);
        }
        var missingFlush = await FlushAndAccountAsync(true, ct).ConfigureAwait(false);
        return new OrderOutcome(
            record.BatchId,
            "repaired",
            "账本 DONE 但缺少 print_success，已补建并补发",
            missingFlush.Sent > 0 && missingFlush.Pending == 0);
    }

    // ------------------------------------------------------------------ print_success / print_fail 消息

    private StationMessage SuccessMessage(
        IncomingTask task,
        int pages,
        int? sheets = null,
        bool? dryRun = null,
        string effectiveDuplex = "off")
    {
        var isDry = dryRun ?? Config.DryRun;
        var data = new JsonObject
        {
            ["task_id"] = StationJson.TaskIdForReport(task.TaskId),
            ["batch_id"] = task.BatchId,
            ["order_id"] = task.OrderId,
            ["page_count"] = pages,
            ["sheets"] = sheets ?? task.ExpectedSheets,
            ["dry_run"] = isDry,
            ["file_name"] = task.FileName ?? "",
        };
        if (!isDry)
        {
            data["copies"] = Math.Clamp(task.Copies, 1, 100);
            data["duplex"] = effectiveDuplex == "on" ? "on" : "off";
            data["page_range"] = task.PageRange ?? "";
            data["is_admin_print"] = StationJson.IsTruthy(RawValue(task, "is_admin_print"));
            if (RawValue(task, "owner_name") is JsonValue ownerValue &&
                ownerValue.GetValueKind() == System.Text.Json.JsonValueKind.String)
            {
                var owner = (ownerValue.TryGetValue<string>(out var s) ? s : "").Trim();
                if (owner.Length > 0)
                {
                    data["owner_name"] = owner;
                }
            }
        }
        return ProtocolMessages.BuildPush(
            StationEvents.PrintSuccess,
            data,
            batchId: task.BatchId,
            stationId: Config.StationId);
    }

    // ------------------------------------------------------------------ outbox flush

    private async Task<FlushResult> TryFlushAsync(bool force, CancellationToken ct)
    {
        try
        {
            return await Cloud.FlushOutboxAsync(force, 100, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is CloudException or LedgerException)
        {
            _log.Warning("补发 outbox 失败：" + ex.Message);
            var pending = 0;
            try
            {
                pending = Ledger.OutboxPendingCount();
            }
            catch (Exception)
            {
                // 账本不可用：无法读取 pending
            }
            return new FlushResult(0, 0, pending, null, ex.Message);
        }
    }

    /// <summary>
    /// 任务内部 flush（dry/real/pass2/fail/HandleDone）的结果也要计入本轮 summary：
    /// 入口与尾部 flush 仍走 <see cref="TryFlushAsync"/>，避免重复累计。
    /// </summary>
    private async Task<FlushResult> FlushAndAccountAsync(bool force, CancellationToken ct)
    {
        var flush = await TryFlushAsync(force, ct).ConfigureAwait(false);
        var summary = _activeSummary;
        if (summary is not null)
        {
            summary.ReportsSent += flush.Sent;
            summary.ReportsPending = flush.Pending;
        }
        return flush;
    }

    // ------------------------------------------------------------------ 本地操作

    public async Task<OrderOutcome?> ConfirmFlipAsync(CancellationToken ct = default)
    {
        var state = _awaitingFlip;
        if (state is null)
        {
            return null;
        }
        return await CompleteManualPass2Async(state, ct).ConfigureAwait(false);
    }

    public async Task<OrderOutcome?> SkipFlipAsync(string reason = "", CancellationToken ct = default)
    {
        var state = _awaitingFlip;
        if (state is null)
        {
            return null;
        }
        return await SkipManualPass2Async(state, reason ?? "", ct).ConfigureAwait(false);
    }

    public async Task<OrderOutcome?> StartHeldTaskAsync(
        string taskIdOrOrderId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(taskIdOrOrderId))
        {
            return null;
        }
        string? matchedKey = null;
        foreach (var entry in _heldStart)
        {
            var task = entry.Value;
            if (task.TaskId == taskIdOrOrderId || task.OrderId == taskIdOrOrderId)
            {
                matchedKey = entry.Key;
                break;
            }
        }
        if (matchedKey is null)
        {
            return null;
        }
        var held = _heldStart[matchedKey];
        _heldStart.Remove(matchedKey);
        SaveHeldTasksSnapshot();
        return await ExecuteTaskAsync(held, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Dispose

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_ownsPrinter && _printer is not null)
        {
            var printer = _printer;
            _printer = null;
            try
            {
                printer.Dispose();
            }
            catch (Exception ex)
            {
                _log.Debug("释放自建打印机适配层失败：" + ex.Message);
            }
        }
    }
}
