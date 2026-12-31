using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Station;

/// <summary>
/// 主机控制台操作结果（与 Python <c>station/control.py</c> 的 ControlResult 对齐）。
/// <see cref="Data"/> 成功时为服务端完整响应对象的克隆；失败时为 null。
/// </summary>
public sealed record ControlResult(
    bool Ok,
    string Message,
    string Code = "",
    int Status = 0,
    JsonObject? Data = null);

/// <summary>
/// 常驻站点主机控制台业务操作层（无 UI 依赖）。
/// 只执行人工控制指令：启停接单、暂停/恢复、能力申报与所有者绑定、同级打印指令、
/// 本机配置修改与 FAULT 清理；不碰后台打印任务的内存状态，也不直接操作账本。
/// token 只放在请求头；所有返回 message 中出现 token 一律替换为 ***。
/// </summary>
public sealed class StationControl
{
    private const string ConsoleUserAgent = "hn-station-console/0.3";
    private const string StatusUserAgent = "hn-station-status-ui/0.2";

    private static readonly JsonSerializerOptions BodyJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly HashSet<string> ControlCommands = new(StringComparer.Ordinal)
    {
        "start_print", "flip_confirm", "flip_skip", "pause", "resume",
    };

    private static readonly HashSet<string> DuplexValues = new(StringComparer.Ordinal)
    {
        "none", "auto", "manual",
    };

    private static readonly Dictionary<string, string> CommandLabels = new(StringComparer.Ordinal)
    {
        ["start_print"] = "已下发「开始出纸」指令",
        ["flip_confirm"] = "已确认翻纸，下发「继续打第 2 趟」指令",
        ["flip_skip"] = "已下发「跳过第 2 趟（进补救）」指令",
        ["pause"] = "已下发暂停指令",
        ["resume"] = "已下发恢复指令",
    };

    private readonly ICloudTransport? _transport;
    private readonly TimeProvider _clock;
    private readonly Func<string, PrinterQueueStatus> _queueChecker;

    public StationControl(
        StationConfig config,
        ICloudTransport? transport = null,
        TimeProvider? clock = null,
        Func<string, PrinterQueueStatus>? queueChecker = null)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        _transport = transport;
        _clock = clock ?? TimeProvider.System;
        _queueChecker = queueChecker ?? (name => StationStatus.CheckPrinterQueue(name));
    }

    /// <summary>当前站点配置；本地配置更新成功后会被替换为新加载的配置。</summary>
    public StationConfig Config { get; set; }

    /// <summary>内部时钟（保留给上层做时间相关扩展；控制动作本身不依赖时钟）。</summary>
    internal TimeProvider Clock => _clock;

    // ------------------------------------------------------------------ 云端控制动作

    public async Task<ControlResult> SetClaimingAsync(bool enable, double timeout = 6.0, CancellationToken ct = default)
    {
        var cfg = Config;
        if (enable)
        {
            var payload = new JsonObject
            {
                ["client_id"] = cfg.StationId,
                ["device_name"] = string.IsNullOrEmpty(cfg.StationName) ? cfg.StationId : cfg.StationName,
            };
            var res = await PostJsonAsync(cfg, "/api/printer/claim", payload, stationApi: false, timeout, ct)
                .ConfigureAwait(false);
            if (res.Ok)
            {
                return new ControlResult(
                    true,
                    "已启用接单：工作台与移动端现在可选择本站",
                    "",
                    res.Status,
                    res.Data);
            }
            return res;
        }

        var releasePayload = new JsonObject
        {
            ["client_id"] = cfg.StationId,
        };
        var releaseRes = await PostJsonAsync(cfg, "/api/printer/release", releasePayload, stationApi: false, timeout, ct)
            .ConfigureAwait(false);
        if (releaseRes.Ok)
        {
            return new ControlResult(
                true,
                "已停止接单：本站已从接单列表中移除",
                "",
                releaseRes.Status,
                releaseRes.Data);
        }
        return releaseRes;
    }

    public async Task<ControlResult> PauseStationAsync(
        string reason = "",
        string mode = "soft",
        double timeout = 6.0,
        CancellationToken ct = default)
    {
        var cfg = Config;
        var cleanMode = (mode ?? "soft").Trim().ToLowerInvariant();
        if (cleanMode is not ("soft" or "hard"))
        {
            cleanMode = "soft";
        }
        var rawReason = reason ?? "";
        var payload = new JsonObject
        {
            ["station_id"] = cfg.StationId,
            ["reason"] = Take(rawReason.Trim(), 200),
            ["mode"] = cleanMode,
        };
        var res = await PostJsonAsync(cfg, "/api/station/pause", payload, stationApi: true, timeout, ct)
            .ConfigureAwait(false);
        if (res.Ok)
        {
            var trimmed = rawReason.Trim();
            var note = trimmed.Length > 0 ? "（" + Take(trimmed, 40) + "）" : "";
            return new ControlResult(true, "站点已暂停接单" + note, "", res.Status, res.Data);
        }
        return res;
    }

    public async Task<ControlResult> ResumeStationAsync(double timeout = 6.0, CancellationToken ct = default)
    {
        var cfg = Config;
        var payload = new JsonObject
        {
            ["station_id"] = cfg.StationId,
        };
        var res = await PostJsonAsync(cfg, "/api/station/resume", payload, stationApi: true, timeout, ct)
            .ConfigureAwait(false);
        if (res.Ok)
        {
            return new ControlResult(true, "站点已恢复接单", "", res.Status, res.Data);
        }
        return res;
    }

    public async Task<ControlResult> BindOwnerAsync(
        string ownerName,
        double timeout = 6.0,
        CancellationToken ct = default)
    {
        var cfg = Config;
        var payload = new JsonObject
        {
            ["client_id"] = cfg.StationId,
            ["owner_name"] = Take((ownerName ?? "").Trim(), 30),
        };
        return await PostJsonAsync(cfg, "/api/printer/bind_owner", payload, stationApi: false, timeout, ct)
            .ConfigureAwait(false);
    }

    public async Task<ControlResult> RegisterStationAsync(
        string? name = null,
        string? ownerName = null,
        string? location = null,
        string? duplex = null,
        bool? autoStart = null,
        int? maxQueue = null,
        bool syncOwnerBinding = true,
        double timeout = 6.0,
        CancellationToken ct = default)
    {
        var cfg = Config;
        if (maxQueue is not null && (maxQueue.Value < 1 || maxQueue.Value > 100))
        {
            return new ControlResult(false, "队列上限必须在 1..100 之间", "INVALID_ARG");
        }
        string? cleanDuplex = null;
        if (duplex is not null)
        {
            cleanDuplex = duplex.Trim().ToLowerInvariant();
            if (!DuplexValues.Contains(cleanDuplex))
            {
                return new ControlResult(false, "双面能力必须是 none / auto / manual", "INVALID_ARG");
            }
        }

        var body = new JsonObject
        {
            ["station_id"] = cfg.StationId,
        };
        var finalName = name is null
            ? (string.IsNullOrEmpty(cfg.StationName) ? cfg.StationId : cfg.StationName)
            : name.Trim();
        if (finalName.Length > 0)
        {
            body["name"] = Take(finalName, 64);
        }
        if (ownerName is not null)
        {
            body["owner_name"] = Take(ownerName.Trim(), 64);
        }
        if (location is not null)
        {
            body["location"] = Take(location.Trim(), 128);
        }
        if (maxQueue is not null)
        {
            body["max_queue"] = maxQueue.Value;
        }

        var caps = new JsonObject();
        if (cleanDuplex is not null)
        {
            caps["duplex"] = cleanDuplex;
        }
        if (autoStart is not null)
        {
            caps["auto_start"] = autoStart.Value;
            body["auto_start"] = autoStart.Value;
        }
        if (caps.Count > 0)
        {
            body["capabilities"] = caps;
        }

        var res = await PostJsonAsync(cfg, "/api/station/register", body, stationApi: true, timeout, ct)
            .ConfigureAwait(false);
        if (!res.Ok)
        {
            return res;
        }

        var ownerWarn = "";
        if (syncOwnerBinding && ownerName is not null)
        {
            var bres = await BindOwnerAsync(ownerName, timeout, ct).ConfigureAwait(false);
            if (!bres.Ok)
            {
                ownerWarn = "（所有者同步失败：" + bres.Message + "）";
            }
        }
        return new ControlResult(
            true,
            "站点档案与能力已同步到云端" + ownerWarn,
            "",
            res.Status,
            res.Data);
    }

    public async Task<ControlResult> SendStationCommandAsync(
        string command,
        int taskId = 0,
        int orderId = 0,
        string batchId = "",
        string reason = "",
        string source = "host_ui",
        string cmdId = "",
        double timeout = 6.0,
        CancellationToken ct = default,
        int? ttlSeconds = null)
    {
        var cfg = Config;
        var cmd = (command ?? "").Trim().ToLowerInvariant();
        if (!ControlCommands.Contains(cmd))
        {
            return new ControlResult(false, "不支持的指令类型：" + cmd, "INVALID_COMMAND");
        }
        var cid = (cmdId ?? "").Trim();
        if (cid.Length == 0)
        {
            cid = "cmd-" + Guid.NewGuid().ToString("N")[..16];
        }
        var cleanSource = (source ?? "").Trim();
        if (cleanSource.Length == 0)
        {
            cleanSource = "host_ui";
        }
        var payload = new JsonObject
        {
            ["station_id"] = cfg.StationId,
            ["command"] = cmd,
            ["cmd_id"] = cid,
            ["source"] = Take(cleanSource, 32),
        };
        if (taskId > 0)
        {
            payload["task_id"] = taskId;
        }
        if (orderId > 0)
        {
            payload["order_id"] = orderId;
        }
        if (!string.IsNullOrEmpty(batchId))
        {
            payload["batch_id"] = Take(batchId.Trim(), 128);
        }
        if (!string.IsNullOrEmpty(reason))
        {
            payload["reason"] = Take(reason.Trim(), 200);
        }
        if (ttlSeconds is not null && ttlSeconds.Value > 0)
        {
            payload["ttl_seconds"] = ttlSeconds.Value;
        }

        var res = await PostJsonAsync(cfg, "/api/station/command", payload, stationApi: true, timeout, ct)
            .ConfigureAwait(false);
        if (!res.Ok)
        {
            return res;
        }

        var duplicate = res.Data is not null && IsTruthy(res.Data["duplicate"]);
        var message = CommandLabels.TryGetValue(cmd, out var label) ? label : "指令已发送";
        if (duplicate)
        {
            message += "（已有同指令在执行，已自动去重）";
        }
        return new ControlResult(true, message, "", res.Status, res.Data);
    }

    // ------------------------------------------------------------------ 本地配置与运维动作

    /// <summary>枚举本机 Windows 打印队列名（本地 + 连接，去重按 Ordinal 排序）；失败返回空。</summary>
    public IReadOnlyList<string> ListWindowsPrinters()
    {
        if (!OperatingSystem.IsWindows())
        {
            return Array.Empty<string>();
        }
        try
        {
            const int printerEnumLocal = 2;
            const int printerEnumConnections = 4;
            const int level = 4;
            const int flags = printerEnumLocal | printerEnumConnections;

            EnumPrintersW(flags, null, level, IntPtr.Zero, 0, out var needed, out _);
            if (needed <= 0)
            {
                return Array.Empty<string>();
            }
            var buffer = Marshal.AllocHGlobal(needed);
            try
            {
                if (!EnumPrintersW(flags, null, level, buffer, needed, out _, out var returned) || returned <= 0)
                {
                    return Array.Empty<string>();
                }
                var stride = Marshal.SizeOf<PrinterInfo4W>();
                var names = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < returned; i++)
                {
                    var info = Marshal.PtrToStructure<PrinterInfo4W>(buffer + i * stride);
                    var printerName = Marshal.PtrToStringUni(info.pPrinterName)?.Trim();
                    if (!string.IsNullOrEmpty(printerName))
                    {
                        names.Add(printerName);
                    }
                }
                var list = names.ToList();
                list.Sort(StringComparer.Ordinal);
                return list;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    public Task<ControlResult> UpdateLocalConfigAsync(
        string configPath,
        bool? dryRun = null,
        string? printerName = null,
        string? paper = null,
        string? stationName = null,
        string? duplexMode = null,
        bool? autoStart = null,
        bool? secondRotate180 = null,
        bool verifyPrinterOnReal = true,
        CancellationToken ct = default)
    {
        StationConfig cfg;
        try
        {
            cfg = StationConfig.Load(configPath);
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ControlResult(false, "读取配置失败：" + ex.Message, "CONFIG_READ_ERROR"));
        }

        var changed = false;
        if (dryRun is not null && dryRun.Value != cfg.DryRun)
        {
            cfg.DryRun = dryRun.Value;
            changed = true;
        }
        if (printerName is not null)
        {
            var pname = printerName.Trim();
            if (!string.Equals(pname, cfg.PrinterName, StringComparison.Ordinal))
            {
                cfg.PrinterName = pname;
                changed = true;
            }
        }
        if (paper is not null)
        {
            var pp = paper.Trim().ToUpperInvariant();
            if (!string.Equals(pp, cfg.Paper, StringComparison.Ordinal))
            {
                cfg.Paper = pp;
                changed = true;
            }
        }
        if (stationName is not null)
        {
            var sname = Take(stationName.Trim(), 64);
            if (!string.Equals(sname, cfg.StationName, StringComparison.Ordinal))
            {
                cfg.StationName = sname;
                changed = true;
            }
        }
        if (duplexMode is not null)
        {
            var dm = duplexMode.Trim().ToLowerInvariant();
            if (!string.Equals(dm, cfg.DuplexMode, StringComparison.Ordinal))
            {
                cfg.DuplexMode = dm;
                changed = true;
            }
        }
        if (autoStart is not null && autoStart.Value != cfg.AutoStart)
        {
            cfg.AutoStart = autoStart.Value;
            changed = true;
        }
        if (secondRotate180 is not null && secondRotate180.Value != cfg.SecondRotate180)
        {
            cfg.SecondRotate180 = secondRotate180.Value;
            changed = true;
        }

        try
        {
            cfg.Validate();
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ControlResult(false, ex.Message, "CONFIG_INVALID"));
        }

        var printerWarn = "";
        if (!cfg.DryRun && verifyPrinterOnReal)
        {
            var chk = _queueChecker(cfg.PrinterName);
            if (chk.Exists == false)
            {
                var detail = string.IsNullOrEmpty(chk.Message) ? cfg.PrinterName : chk.Message;
                return Task.FromResult(new ControlResult(false, "真机校验失败：" + detail, "PRINTER_NOT_FOUND"));
            }
            if (chk.Exists is null)
            {
                printerWarn = "（未检测到打印机）";
            }
        }

        string saved;
        try
        {
            saved = cfg.Save(configPath);
        }
        catch (Exception ex)
        {
            return Task.FromResult(new ControlResult(false, "保存配置失败：" + ex.Message, "CONFIG_SAVE_ERROR"));
        }

        Config = cfg;
        var note = changed
            ? "配置已保存（如切换了运行模式或打印机，重启站点后台任务后生效）"
            : "本地配置无变更";
        var data = new JsonObject
        {
            ["config_path"] = saved,
            ["changed"] = changed,
            ["dry_run"] = cfg.DryRun,
        };
        return Task.FromResult(new ControlResult(true, note + printerWarn, "", 0, data));
    }

    public ControlResult ClearFaultFile(StationConfig? config = null)
    {
        var cfg = config ?? Config;
        var faultPath = Path.Combine(cfg.DataDirPath, "FAULT");
        if (!File.Exists(faultPath) && !Directory.Exists(faultPath))
        {
            return new ControlResult(true, "当前没有 FAULT 故障标记");
        }
        try
        {
            File.Delete(faultPath);
        }
        catch (Exception ex)
        {
            return new ControlResult(false, "清除 FAULT 失败：" + ex.Message, "FAULT_CLEAR_FAILED");
        }
        return new ControlResult(
            true,
            "已清除 FAULT 标记（若站点任务已退出，请重启站点后台任务）",
            "",
            0,
            new JsonObject { ["path"] = faultPath });
    }

    public IReadOnlyList<string> ReadRecentLogs(StationConfig? config = null, int maxLines = 120)
    {
        var cfg = config ?? Config;
        var path = Path.Combine(cfg.LogsDir, "station.log");
        if (!File.Exists(path))
        {
            return Array.Empty<string>();
        }
        byte[]? raw;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var size = stream.Length;
            var start = Math.Max(0L, size - 131072L);
            stream.Seek(start, SeekOrigin.Begin);
            var remaining = size - start;
            if (remaining <= 0)
            {
                return Array.Empty<string>();
            }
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Array.Empty<string>();
        }

        var text = Encoding.UTF8.GetString(raw);
        var lines = new List<string>();
        foreach (var line in SplitLines(text))
        {
            var clean = line.TrimEnd('\r');
            if (!string.IsNullOrWhiteSpace(clean))
            {
                lines.Add(clean);
            }
        }
        var take = Math.Max(1, maxLines);
        if (lines.Count <= take)
        {
            return lines;
        }
        return lines.GetRange(lines.Count - take, take);
    }

    public async Task<StationCloudState> FetchCloudStateAsync(double timeout = 4.0, CancellationToken ct = default)
    {
        var cfg = Config;
        var token = (cfg.Token ?? "").Trim();
        var url = (cfg.ApiUrl ?? "").TrimEnd('/')
            + "/api/station/state?client_id="
            + Uri.EscapeDataString(cfg.StationId ?? "");
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accept"] = "application/json",
            ["X-Station-API"] = "1",
            ["X-Printer-Token"] = cfg.Token ?? "",
            ["X-Station-Id"] = cfg.StationId ?? "",
            ["User-Agent"] = StatusUserAgent,
        };

        ICloudTransport? owned = null;
        try
        {
            var transport = _transport;
            if (transport is null)
            {
                try
                {
                    owned = new HttpCloudTransport(timeout);
                }
                catch (Exception ex)
                {
                    return StationCloudState.Failure(Sanitize(
                        ex.GetType().Name + ": " + Take(ex.Message, 120), token));
                }
                transport = owned;
            }

            CloudHttpResponse response;
            try
            {
                response = await transport.RequestAsync("GET", url, headers, null, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return StationCloudState.Failure(Sanitize(
                    ex.GetType().Name + ": " + Take(ex.Message, 120), token));
            }

            var status = response.Status;
            if (status < 200 || status > 299)
            {
                return StationCloudState.Failure(Sanitize("HTTP " + status, token));
            }

            var text = response.Body is null ? "" : Encoding.UTF8.GetString(response.Body);
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(text);
            }
            catch (JsonException ex)
            {
                // 子类型（JsonReaderException 等）归一化为 JsonException，UI 文案稳定
                return StationCloudState.Failure(Sanitize(
                    "JsonException: " + Take(ex.Message, 120), token));
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return StationCloudState.Failure(Sanitize(
                    ex.GetType().Name + ": " + Take(ex.Message, 120), token));
            }

            if (parsed is not JsonObject obj || !IsTrue(obj["success"]))
            {
                string msg;
                if (parsed is JsonObject badObj)
                {
                    if (badObj.TryGetPropertyValue("message", out var msgNode))
                    {
                        msg = msgNode is null ? "None" : JsonText(msgNode);
                    }
                    else
                    {
                        msg = "unknown";
                    }
                }
                else
                {
                    msg = "unknown";
                }
                return StationCloudState.Failure(Sanitize("云端返回失败：" + Take(msg, 160), token));
            }

            return SanitizeCloudState(ParseCloudState(obj), token);
        }
        finally
        {
            owned?.Dispose();
        }
    }

    // ------------------------------------------------------------------ 内部实现

    private async Task<ControlResult> PostJsonAsync(
        StationConfig cfg,
        string path,
        JsonObject payload,
        bool stationApi,
        double timeout,
        CancellationToken ct)
    {
        var token = (cfg.Token ?? "").Trim();
        var url = (cfg.ApiUrl ?? "").TrimEnd('/') + path;
        var body = Encoding.UTF8.GetBytes(payload.ToJsonString(BodyJsonOptions));
        var headers = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Accept"] = "application/json",
            ["Content-Type"] = "application/json; charset=utf-8",
            ["X-Printer-Token"] = cfg.Token ?? "",
            ["X-Client-Id"] = cfg.StationId ?? "",
            ["User-Agent"] = ConsoleUserAgent,
        };
        if (stationApi)
        {
            headers["X-Station-API"] = "1";
            headers["X-Station-Id"] = cfg.StationId ?? "";
        }

        ICloudTransport? owned = null;
        try
        {
            var transport = _transport;
            if (transport is null)
            {
                try
                {
                    owned = new HttpCloudTransport(timeout);
                }
                catch (Exception ex)
                {
                    return new ControlResult(false, Sanitize("网络错误：" + ex.Message, token), "NETWORK_ERROR");
                }
                transport = owned;
            }

            CloudHttpResponse response;
            try
            {
                response = await transport.RequestAsync("POST", url, headers, body, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return new ControlResult(false, Sanitize("网络错误：" + ex.Message, token), "NETWORK_ERROR");
            }

            var status = response.Status;
            if (status < 200 || status > 299)
            {
                var errObj = TryParseObject(response.Body);
                var code = ReadStringOrEmpty(errObj, "code");
                var message = ReadStringOrEmpty(errObj, "message");
                if (message.Length == 0)
                {
                    message = "HTTP " + status;
                }
                return new ControlResult(false, Sanitize(message, token), code, status, null);
            }

            var obj = TryParseObject(response.Body);
            if (obj is null)
            {
                return new ControlResult(
                    false,
                    "服务端返回格式异常（HTTP " + status + "）",
                    "BAD_RESPONSE",
                    status,
                    null);
            }

            var ok = IsTrue(obj["success"]);
            var msg = ReadStringOrEmpty(obj, "message");
            if (msg.Length == 0)
            {
                msg = ok ? "操作成功" : "操作失败";
            }
            var responseCode = ReadStringOrEmpty(obj, "code");
            return new ControlResult(
                ok,
                Sanitize(msg, token),
                responseCode,
                status,
                (JsonObject)obj.DeepClone());
        }
        finally
        {
            owned?.Dispose();
        }
    }

    private static StationCloudState ParseCloudState(JsonObject obj)
    {
        var station = obj["station"] as JsonObject ?? new JsonObject();
        var status = JsonText(obj["status"]);
        if (status.Length == 0)
        {
            status = JsonText(station["status"]);
        }

        var onlineNode = obj["online"];
        if (onlineNode is null)
        {
            onlineNode = station["online"];
        }
        var online = onlineNode is null ? string.Equals(status, "online", StringComparison.Ordinal) : IsTruthy(onlineNode);

        var paused = IsTruthy(obj["paused"]) || string.Equals(status, "paused", StringComparison.Ordinal);
        var takeOrders = IsTruthy(obj["take_orders"]);

        bool? claiming;
        var claimingNode = obj["claiming"];
        if (claimingNode is null)
        {
            claimingNode = station["claiming"];
        }
        if (claimingNode is null)
        {
            claiming = paused ? null : takeOrders;
        }
        else
        {
            claiming = IsTruthy(claimingNode);
        }

        JsonObject caps;
        if (obj["capabilities"] is JsonObject topCaps)
        {
            caps = (JsonObject)topCaps.DeepClone();
        }
        else if (station["capabilities"] is JsonObject stationCaps)
        {
            caps = (JsonObject)stationCaps.DeepClone();
        }
        else
        {
            caps = new JsonObject();
        }

        JsonNode? autoStartNode = obj["auto_start"];
        if (autoStartNode is null)
        {
            if (caps.TryGetPropertyValue("auto_start", out var capAutoStart))
            {
                autoStartNode = capAutoStart;
            }
            else
            {
                autoStartNode = JsonValue.Create(true);
            }
        }
        var autoStart = IsTruthy(autoStartNode);

        var pauseReason = JsonText(obj["pause_reason"]);
        var queueDepth = PyInt(obj["queue_depth"]);
        var maxQueue = PyInt(obj["max_queue"]);
        if (maxQueue <= 0)
        {
            maxQueue = PyInt(station["max_queue"]);
        }
        var lastSeen = JsonText(obj["last_seen"]);
        if (lastSeen.Length == 0)
        {
            lastSeen = JsonText(station["last_seen"]);
        }
        var current = obj["current"]?.DeepClone();
        var stage = JsonText(obj["stage"]);

        JsonObject? awaitingFlip = null;
        if (obj["awaiting_flip"] is JsonObject flip)
        {
            awaitingFlip = (JsonObject)flip.DeepClone();
        }

        var pending = new List<JsonObject>();
        if (obj["pending_commands"] is JsonArray pendingArray)
        {
            foreach (var item in pendingArray)
            {
                if (item is JsonObject itemObj)
                {
                    pending.Add((JsonObject)itemObj.DeepClone());
                }
            }
        }
        var preview = new List<JsonObject>();
        if (obj["queue_preview"] is JsonArray previewArray)
        {
            foreach (var item in previewArray)
            {
                if (item is JsonObject itemObj)
                {
                    preview.Add((JsonObject)itemObj.DeepClone());
                }
            }
        }

        var ownerName = JsonText(station["owner_name"]);
        if (ownerName.Length == 0)
        {
            ownerName = JsonText(obj["owner_name"]);
        }

        return new StationCloudState
        {
            Success = true,
            Error = "",
            Status = status,
            Online = online,
            Paused = paused,
            PauseReason = pauseReason,
            TakeOrders = takeOrders,
            Claiming = claiming,
            QueueDepth = queueDepth,
            MaxQueue = maxQueue,
            LastSeen = lastSeen,
            Current = current,
            Stage = stage,
            Capabilities = caps,
            AutoStart = autoStart,
            StationName = JsonText(station["name"]),
            OwnerName = ownerName,
            Location = JsonText(station["location"]),
            AwaitingFlip = awaitingFlip,
            PendingCommands = pending,
            QueuePreview = preview,
        };
    }

    private static StationCloudState SanitizeCloudState(StationCloudState state, string token)
    {
        if (token.Length > 0 && state.Error.Contains(token, StringComparison.Ordinal))
        {
            state.Error = state.Error.Replace(token, "***", StringComparison.Ordinal);
        }
        return state;
    }

    /// <summary>token 脱敏：所有返回文案里出现的设备 token 一律替换为 ***。</summary>
    internal static string Sanitize(string text, string token)
    {
        var value = text ?? "";
        if (!string.IsNullOrEmpty(token) && value.Contains(token, StringComparison.Ordinal))
        {
            value = value.Replace(token, "***", StringComparison.Ordinal);
        }
        return value;
    }

    internal static string Take(string? value, int max)
    {
        var text = value ?? "";
        return text.Length <= max ? text : text[..max];
    }

    private static JsonObject? TryParseObject(byte[]? raw)
    {
        if (raw is null || raw.Length == 0)
        {
            return null;
        }
        var text = Encoding.UTF8.GetString(raw);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        try
        {
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static string ReadStringOrEmpty(JsonObject? obj, string key)
    {
        if (obj is null || !obj.TryGetPropertyValue(key, out var node) || node is null)
        {
            return "";
        }
        return JsonText(node);
    }

    private static string JsonText(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "";
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String:
                        return value.GetValue<string>();
                    case JsonValueKind.Number:
                        return value.ToJsonString();
                    case JsonValueKind.True:
                        return "True";
                    case JsonValueKind.False:
                        return "False";
                    default:
                        return "";
                }
            default:
                return "";
        }
    }

    private static bool IsTrue(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    /// <summary>Python bool(x) 语义（truthy），用于服务端字段宽松归一化。</summary>
    internal static bool IsTruthy(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return false;
            case JsonObject jobj:
                return jobj.Count > 0;
            case JsonArray jarr:
                return jarr.Count > 0;
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.True:
                        return true;
                    case JsonValueKind.False:
                    case JsonValueKind.Null:
                        return false;
                    case JsonValueKind.String:
                        return value.GetValue<string>().Length > 0;
                    case JsonValueKind.Number:
                        if (value.TryGetValue<double>(out var d))
                        {
                            return d != 0;
                        }
                        if (value.TryGetValue<long>(out var l))
                        {
                            return l != 0;
                        }
                        if (value.TryGetValue<int>(out var i))
                        {
                            return i != 0;
                        }
                        if (value.TryGetValue<decimal>(out var m))
                        {
                            return m != 0;
                        }
                        return true;
                    default:
                        return false;
                }
            default:
                return false;
        }
    }

    private static int PyInt(JsonNode? node)
    {
        if (!IsTruthy(node))
        {
            return 0;
        }
        try
        {
            if (node is not JsonValue value)
            {
                return 0;
            }
            switch (value.GetValueKind())
            {
                case JsonValueKind.Number:
                    if (value.TryGetValue<int>(out var i))
                    {
                        return i;
                    }
                    if (value.TryGetValue<long>(out var l))
                    {
                        return (int)l;
                    }
                    if (value.TryGetValue<double>(out var d))
                    {
                        return (int)d;
                    }
                    if (value.TryGetValue<decimal>(out var m))
                    {
                        return (int)m;
                    }
                    return 0;
                case JsonValueKind.String:
                    return int.TryParse(value.GetValue<string>().Trim(), out var parsed) ? parsed : 0;
                default:
                    return 0;
            }
        }
        catch
        {
            return 0;
        }
    }

    internal static List<string> SplitLines(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r' || c == '\n')
            {
                lines.Add(text[start..i]);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }
                start = i + 1;
            }
        }
        if (start < text.Length)
        {
            lines.Add(text[start..]);
        }
        return lines;
    }

    // ------------------------------------------------------------------ Win32 枚举打印机队列

    [StructLayout(LayoutKind.Sequential)]
    private struct PrinterInfo4W
    {
        public IntPtr pPrinterName;
        public IntPtr pServerName;
        public uint Attributes;
    }

    [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumPrintersW(
        int flags,
        string? name,
        int level,
        IntPtr printerEnum,
        int cbBuf,
        out int pcbNeeded,
        out int pcReturned);
}
