using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Cloud;

public sealed record CloudPullResult(bool Success, int Accepted, int Duplicates, int Invalid, int Requests, string? Error);

public sealed record CloudPullOnceResult(bool Success, int Accepted, int Duplicates, int Invalid, string? Error);
public sealed record CloudPricingFetchResult(bool Success, JsonObject? Pricing, string? Error);
public sealed record CloudPricingSyncResult(bool Success, JsonObject? Pricing, bool Cached, string? Error);
public sealed record CloudUploadResult(
    bool Success,
    string? FileId,
    string? OriginalName,
    long Size,
    int PageCount,
    long ServerTs,
    string? Error);
public sealed record CloudThumbnailResult(bool Success, string? Error, int Status = 0);
public sealed record CloudTakeOrdersResult(bool Success, int Status, string Message);

public sealed record CloudOrderNumberResult(bool Success, int Status, string OrderNumber, string Message);

public sealed record CloudLocalOrderResult(bool Success, int Status, string OrderNumber, string Message);

/// <summary>
/// W2 云端 HTTP 补充通道（与 Socket.IO 推送双通道对齐 Python CloudClient）：
///   · 认证统一用 CloudDeviceTokenRecovery.BuildHeaders()（X-Printer-Token/X-Client-Id 头），不拼 token 到 URL；
///   · 每次请求都用当前最新凭据；HTTP 401/403 同样走 recovery 只救一次，成功则用新头重试一次；
///   · PullQueuedOrdersAsync GET /api/pull_queued_orders?client_id=...&sched_proto=1 连续拉取（后端每次只给 1 条），
///     解析 CloudPrintTask 后交 CloudTaskInbox.TryAccept 去重；单条坏数据跳过不拖垮整轮；
///   · PostOrderActionAsync：accepted/abandoned 离线状态重放的 HTTP 侧（2xx=Delivered、4xx=Rejected、5xx/网络=Retry）；
///   · ReplayOutboxAsync：sent/failed 走实时回调（原样 payload，仅补 task_id 如缺）；accepted/abandoned 走 HTTP。
/// </summary>
public sealed class CloudHttpClient
{
    private readonly HttpClient _http;
    private readonly string _apiBase;
    private readonly string _clientId;
    private readonly CloudDeviceTokenRecovery _recovery;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private static readonly TimeSpan[] LocalOrderThumbRetryDelays =
    {
        TimeSpan.FromSeconds(1.5),
        TimeSpan.FromSeconds(3.0),
    };
    /// <summary>向上报本机可用 Markdown 引擎（逗号分隔，随 pull 查询传给后端设备能力）。null/空 = 不下发参数（旧契约）。</summary>
    public Func<string>? MdEnginesReport { get; set; }

    public CloudHttpClient(
        HttpClient http,
        string apiBaseUrl,
        string clientId,
        CloudDeviceTokenRecovery recovery,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        if (!Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("云端地址必须是 http/https 绝对地址", nameof(apiBaseUrl));
        }

        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 64)
        {
            throw new ArgumentException("client_id 必须非空且不超过 64 字符", nameof(clientId));
        }

        _apiBase = apiBaseUrl.TrimEnd('/');
        _clientId = clientId;
        _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// 连续拉取排队任务直到本轮无新接收（后端每次 LIMIT 1）；maxRounds 防止异常后端导致死循环。
    /// 返回本批新接受条数/重复数/无效数/请求数；失败时 Success=false 并带错误文本（不抛网络异常）。
    /// </summary>
    public async Task<CloudPullResult> PullQueuedOrdersAsync(CloudTaskInbox inbox, int maxRounds = 20, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inbox);
        var rounds = Math.Max(1, maxRounds);
        var accepted = 0;
        var duplicates = 0;
        var invalid = 0;
        var requests = 0;
        for (var round = 0; round < rounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await PullOnceAsync(inbox, cancellationToken).ConfigureAwait(false);
            requests++;
            accepted += result.Accepted;
            duplicates += result.Duplicates;
            invalid += result.Invalid;
            if (!result.Success)
            {
                return new CloudPullResult(false, accepted, duplicates, invalid, requests, result.Error);
            }

            if (result.Accepted == 0)
            {
                break;
            }
        }

        return new CloudPullResult(true, accepted, duplicates, invalid, requests, null);
    }

    /// <summary>
    /// 读取云端定价 GET /api/pricing（公开接口，对齐 Python GUI _sync_pricing：不带 token）。
    /// 成功返回服务端原始 pricing 对象（深拷贝）；失败返回 Success=false + 可读错误，不抛网络异常（取消照抛）。
    /// </summary>
    public async Task<CloudPricingFetchResult> FetchPricingAsync(CancellationToken cancellationToken = default)
    {
        var uri = _apiBase + "/api/pricing";
        try
        {
            using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new CloudPricingFetchResult(false, null, $"HTTP 定价拉取失败：HTTP {(int)response.StatusCode}");
            }

            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonObject? root;
            try
            {
                root = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException exception)
            {
                return new CloudPricingFetchResult(false, null, "HTTP 定价响应不是有效 JSON：" + exception.Message);
            }

            if (root is null || !(root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok))
            {
                var message = root?["message"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : "success=false";
                return new CloudPricingFetchResult(false, null, "HTTP 定价拉取未成功：" + message);
            }

            if (root["pricing"] is not JsonObject pricing)
            {
                return new CloudPricingFetchResult(false, null, "HTTP 定价响应缺少 pricing 对象");
            }

            return new CloudPricingFetchResult(true, (JsonObject)pricing.DeepClone(), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or InvalidOperationException)
        {
            return new CloudPricingFetchResult(false, null, "HTTP 定价拉取异常：" + exception.Message);
        }
    }

    /// <summary>拉取云端定价并写入本地兜底缓存（无有效计价字段时保留旧缓存，Cached=false）。</summary>
    public async Task<CloudPricingSyncResult> FetchAndSavePricingAsync(CloudPricingCache cache, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cache);
        var fetched = await FetchPricingAsync(cancellationToken).ConfigureAwait(false);
        if (!fetched.Success || fetched.Pricing is null)
        {
            return new CloudPricingSyncResult(false, fetched.Pricing, false, fetched.Error);
        }

        var saved = cache.Save(fetched.Pricing, "cloud");
        return new CloudPricingSyncResult(true, fetched.Pricing, saved is not null, null);
    }

    private async Task<CloudPullOnceResult> PullOnceAsync(CloudTaskInbox inbox, CancellationToken cancellationToken)
    {
        var mdEngines = MdEnginesReport?.Invoke() ?? "";
        var uri = _apiBase + "/api/pull_queued_orders?client_id=" + Uri.EscapeDataString(_clientId) + "&sched_proto=1"
            + (string.IsNullOrWhiteSpace(mdEngines) ? "" : "&md_engines=" + Uri.EscapeDataString(mdEngines));
        var (response, sendError) = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, uri), cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return new CloudPullOnceResult(false, 0, 0, 0, "HTTP 拉单异常：" + sendError);
        }

        using var httpResponse = response;
        if (!httpResponse.IsSuccessStatusCode)
        {
            return new CloudPullOnceResult(false, 0, 0, 0, $"HTTP 拉单失败：HTTP {(int)httpResponse.StatusCode}");
        }

        string text;
        try
        {
            text = await httpResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException or OperationCanceledException)
        {
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            return new CloudPullOnceResult(false, 0, 0, 0, "HTTP 拉单读取失败：" + exception.Message);
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException exception)
        {
            return new CloudPullOnceResult(false, 0, 0, 0, "HTTP 拉单响应不是有效 JSON：" + exception.Message);
        }

        if (root is null || !(root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok))
        {
            var message = root?["message"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : "success=false";
            return new CloudPullOnceResult(false, 0, 0, 0, "HTTP 拉单未成功：" + message);
        }

        var accepted = 0;
        var duplicates = 0;
        var invalid = 0;
        if (root["orders"] is JsonArray orders)
        {
            foreach (var entry in orders)
            {
                if (!CloudPrintTaskParser.TryParse(entry, out var task))
                {
                    invalid++;
                    continue;
                }

                if (inbox.TryAccept(task!, out var reason))
                {
                    accepted++;
                }
                else if (reason == "duplicate")
                {
                    duplicates++;
                }
                else
                {
                    invalid++;
                }
            }
        }

        return new CloudPullOnceResult(true, accepted, duplicates, invalid, null);
    }

    public async Task<CloudStatusSendOutcome> PostAcceptOrderAsync(int orderId, CancellationToken cancellationToken = default) =>
        await PostOrderActionAsync("accept_order", orderId, cancellationToken).ConfigureAwait(false);

    public async Task<CloudStatusSendOutcome> PostAbandonOrderAsync(int orderId, CancellationToken cancellationToken = default) =>
        await PostOrderActionAsync("abandon_order", orderId, cancellationToken).ConfigureAwait(false);

    /// <summary>打回云端订单（POST /api/reject_order {order_id, reason}，后端记为 rejected 而非 failed）。</summary>
    public async Task<CloudTakeOrdersResult> PostRejectOrderAsync(int orderId, string reason = "", CancellationToken cancellationToken = default)
    {
        if (orderId <= 0) return new CloudTakeOrdersResult(false, 400, "无效 order_id");
        var body = new JsonObject
        {
            ["order_id"] = orderId,
            ["client_id"] = _clientId,
        };
        if (!string.IsNullOrWhiteSpace(reason)) body["reason"] = reason.Trim();
        var (httpOk, status, json, error) = await CallAuthorizedJsonAsync(
            HttpMethod.Post, "/api/reject_order", body, cancellationToken).ConfigureAwait(false);
        var ok = httpOk && (json?["success"] is JsonValue v ? v.TryGetValue<bool>(out var b) && b : true);
        var message = json?["message"] is JsonValue mv && mv.TryGetValue<string>(out var msg)
            ? msg
            : (error ?? (ok ? "已打回" : "HTTP " + status));
        return new CloudTakeOrdersResult(ok, status, message);
    }

    /// <summary>上报本机接单/转换/暂停模式（POST /api/printer/mode）。</summary>
    public Task<CloudTakeOrdersResult> PostDeviceModeAsync(
        bool acceptOrders,
        bool convertWorker,
        string pauseSource = "",
        string pauseReason = "",
        string pauseUntil = "",
        CancellationToken cancellationToken = default) =>
        PostTakeOrdersAsync("mode", new JsonObject
        {
            ["client_id"] = _clientId,
            ["accept_orders"] = acceptOrders,
            ["convert_worker"] = convertWorker,
            ["pause_source"] = pauseSource ?? "",
            ["pause_reason"] = pauseReason ?? "",
            ["pause_until"] = pauseUntil ?? "",
        }, cancellationToken);

    /// <summary>暂停接单期间把刚下发的任务退回服务端排队（POST /api/printer/pause_deferred）。</summary>
    public Task<CloudTakeOrdersResult> PostPauseDeferredAsync(
        int taskId,
        int? orderId = null,
        string reason = "",
        CancellationToken cancellationToken = default)
    {
        var body = new JsonObject
        {
            ["client_id"] = _clientId,
            ["task_id"] = taskId,
            ["reason"] = string.IsNullOrWhiteSpace(reason) ? "paused" : reason.Trim(),
        };
        if (orderId is > 0) body["order_id"] = orderId.Value;
        return PostTakeOrdersAsync("pause_deferred", body, cancellationToken);
    }

    /// <summary>上报本机打印队列双面能力（硬规矩 20：POST /api/printer/capability）。</summary>
    public Task<CloudTakeOrdersResult> PostPrinterCapabilityAsync(JsonObject payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var copy = (JsonObject)payload.DeepClone();
        if (!copy.ContainsKey("client_id")) copy["client_id"] = _clientId;
        return PostTakeOrdersAsync("capability", copy, cancellationToken);
    }

    /// <summary>
    /// 获取云端收支配置里记录的全部成员（GET /api/finance/config → data.config.members[].name），
    /// 供主窗口「归属」下拉动态同步（与 Python _refresh_owner_names_from_cloud_net 同源）。
    /// 返回 null 表示请求失败或云端尚未保存收支配置（保留现有名单）；返回空列表表示云端配置已存在但没有成员。
    /// </summary>
    public async Task<IReadOnlyList<string>?> GetMembersAsync(CancellationToken cancellationToken = default)
    {
        var (httpOk, _, json, _) = await CallAuthorizedJsonAsync(HttpMethod.Get, "/api/finance/config", null, cancellationToken).ConfigureAwait(false);
        if (!httpOk || json is null) return null;
        if (json["success"] is not JsonValue successValue || !successValue.TryGetValue<bool>(out var success) || !success)
        {
            return null;
        }
        if (json["data"] is null)
        {
            return null;
        }

        // data 存在但缺少 config/members：云端配置已存在但没有成员（不是请求失败），返回空列表。
        var array = json["data"] is JsonObject data && data["config"] is JsonObject config
            ? config["members"] as JsonArray ?? new JsonArray()
            : new JsonArray();
        var result = new List<string>();
        foreach (var node in array)
        {
            if (node is JsonObject member && member["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var name))
            {
                var trimmed = name.Trim();
                if (trimmed.Length == 0 || trimmed is "张三" or "李四" or "王五") continue;
                if (!result.Contains(trimmed, StringComparer.Ordinal)) result.Add(trimmed);
            }
        }

        return result;
    }

    /// <summary>向云端预占正式订单号并创建 reserved 订单（POST /api/next_order_number）。</summary>
    public async Task<CloudOrderNumberResult> PostNextOrderNumberAsync(JsonObject payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var body = (JsonObject)payload.DeepClone();
        if (!body.ContainsKey("client_id")) body["client_id"] = _clientId;
        var (httpOk, status, json, error) = await CallAuthorizedJsonAsync(HttpMethod.Post, "/api/next_order_number", body, cancellationToken).ConfigureAwait(false);
        var orderNumber = json?["order_number"] is JsonValue ov && ov.TryGetValue<string>(out var num) ? num.Trim() : "";
        var ok = httpOk && orderNumber.Length > 0;
        var message = json?["message"] is JsonValue mv && mv.TryGetValue<string>(out var msg)
            ? msg
            : (error ?? (ok ? "已分配" : "HTTP " + status));
        return new CloudOrderNumberResult(ok, status, orderNumber, message);
    }

    /// <summary>上报本机完成的本地打印订单（POST /api/local_orders）。</summary>
    public async Task<CloudLocalOrderResult> PostLocalOrderAsync(JsonObject payload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var body = (JsonObject)payload.DeepClone();
        if (!body.ContainsKey("client_id")) body["client_id"] = _clientId;
        var (httpOk, status, json, error) = await CallAuthorizedJsonAsync(HttpMethod.Post, "/api/local_orders", body, cancellationToken).ConfigureAwait(false);
        var ok = httpOk && (json?["success"] is JsonValue sv ? sv.TryGetValue<bool>(out var b) && b : true);
        var orderNumber = json?["order_number"] is JsonValue ov && ov.TryGetValue<string>(out var num) ? num.Trim() : "";
        var message = json?["message"] is JsonValue mv && mv.TryGetValue<string>(out var msg)
            ? msg
            : (error ?? (ok ? "已同步" : "HTTP " + status));
        return new CloudLocalOrderResult(ok, status, orderNumber, message);
    }

    /// <summary>放弃已预占但未打印的云端订单号（POST /api/abandon_reserved_order）。</summary>
    public async Task<CloudTakeOrdersResult> PostAbandonReservedOrderAsync(string orderNumber, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(orderNumber)) return new CloudTakeOrdersResult(false, 400, "空订单号");
        var body = new JsonObject
        {
            ["order_id"] = orderNumber.Trim(),
            ["order_number"] = orderNumber.Trim(),
            ["client_id"] = _clientId,
        };
        var (httpOk, status, json, error) = await CallAuthorizedJsonAsync(HttpMethod.Post, "/api/abandon_reserved_order", body, cancellationToken).ConfigureAwait(false);
        var ok = httpOk && (json?["success"] is JsonValue sv ? sv.TryGetValue<bool>(out var b) && b : true);
        var message = json?["message"] is JsonValue mv && mv.TryGetValue<string>(out var msg)
            ? msg
            : (error ?? (ok ? "已放弃预占单" : "HTTP " + status));
        return new CloudTakeOrdersResult(ok, status, message);
    }

    /// <summary>
    /// 启用到本机接单：POST /api/printer/claim {client_id, device_name, owner_name}。
    /// 与 Python CloudClient.claim_printer 同契约；被其他在线设备占用时后端返回 success=false，本方法不抛。
    /// </summary>
    public Task<CloudTakeOrdersResult> ClaimPrinterAsync(string deviceName, string ownerName, CancellationToken cancellationToken = default) =>
        PostTakeOrdersAsync("claim", new JsonObject
        {
            ["client_id"] = _clientId,
            ["device_name"] = deviceName ?? "",
            ["owner_name"] = ownerName ?? "",
        }, cancellationToken);

    /// <summary>关闭本机接单：POST /api/printer/release {client_id}。</summary>
    public Task<CloudTakeOrdersResult> ReleasePrinterAsync(CancellationToken cancellationToken = default) =>
        PostTakeOrdersAsync("release", new JsonObject { ["client_id"] = _clientId }, cancellationToken);

    private async Task<CloudTakeOrdersResult> PostTakeOrdersAsync(string action, JsonObject body, CancellationToken cancellationToken)
    {
        var (httpOk, status, json, error) = await CallAuthorizedJsonAsync(
            HttpMethod.Post, "/api/printer/" + action, body, cancellationToken).ConfigureAwait(false);
        var ok = httpOk && json?["success"] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
        var message = json?["message"] is JsonValue mv && mv.TryGetValue<string>(out var msg)
            ? msg
            : (error ?? (ok ? "" : "HTTP " + status));
        return new CloudTakeOrdersResult(ok, status, message);
    }

    private async Task<CloudStatusSendOutcome> PostOrderActionAsync(string action, int orderId, CancellationToken cancellationToken)
    {
        if (action is not ("accept_order" or "abandon_order"))
        {
            throw new ArgumentException("未知订单动作：" + action, nameof(action));
        }

        if (orderId <= 0)
        {
            return CloudStatusSendOutcome.Rejected;
        }

        var uri = _apiBase + "/api/" + action;
        var (response, _) = await SendAuthorizedAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(new JsonObject { ["order_id"] = orderId }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            return request;
        }, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return CloudStatusSendOutcome.Retry;
        }

        using var httpResponse = response;
        var code = (int)httpResponse.StatusCode;
        if (httpResponse.IsSuccessStatusCode)
        {
            return CloudStatusSendOutcome.Delivered;
        }

        if (code is >= 400 and < 500)
        {
            return CloudStatusSendOutcome.Rejected;
        }

        return CloudStatusSendOutcome.Retry;
    }

    /// <summary>
    /// 本机设备上传文件到云端（POST /api/publisher/upload，multipart：file + 可选 file_name/retention_hours/target_client_id）；
    /// 认证走 X-Printer-Token + X-Client-Id（publisher 路径，admin scope）；401/403 按统一规则自愈重试一次（重新开流）。
    /// </summary>
    public async Task<CloudUploadResult> UploadFileAsync(
        string filePath,
        string? displayName = null,
        int retentionHours = 0,
        string? targetClientId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new CloudUploadResult(false, null, null, 0, 0, 0, "上传文件不存在");
        }

        var fileName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(filePath) : displayName;
        var uri = _apiBase + "/api/publisher/upload";
        var (response, sendError) = await SendAuthorizedAsync(() =>
        {
            var form = new MultipartFormDataContent();
            var stream = new StreamContent(File.OpenRead(filePath));
            form.Add(stream, "file", fileName);
            form.Add(new StringContent(fileName, Encoding.UTF8), "file_name");
            if (retentionHours > 0)
            {
                form.Add(new StringContent(retentionHours.ToString(System.Globalization.CultureInfo.InvariantCulture)), "retention_hours");
            }

            if (!string.IsNullOrWhiteSpace(targetClientId))
            {
                form.Add(new StringContent(targetClientId), "target_client_id");
            }

            return new HttpRequestMessage(HttpMethod.Post, uri) { Content = form };
        }, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return new CloudUploadResult(false, null, null, 0, 0, 0, "HTTP 上传异常：" + sendError);
        }

        using (response)
        {
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException)
            {
                return new CloudUploadResult(false, null, null, 0, 0, 0, "HTTP 上传读取失败：" + exception.Message);
            }

            JsonObject? root = null;
            try
            {
                root = JsonNode.Parse(text) as JsonObject;
            }
            catch (JsonException)
            {
            }

            if (!response.IsSuccessStatusCode || root is null || !(root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok))
            {
                var message = root?["message"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : $"HTTP {(int)response.StatusCode}";
                return new CloudUploadResult(false, null, null, 0, 0, 0, "HTTP 上传失败：" + message);
            }

            return new CloudUploadResult(
                true,
                root["file_id"] is JsonValue fv && fv.TryGetValue<string>(out var fileId) ? fileId : null,
                root["original_name"] is JsonValue ov && ov.TryGetValue<string>(out var originalName) ? originalName : null,
                ReadLong(root["size"]) ?? 0,
                (int)(ReadLong(root["page_count"]) ?? 0),
                ReadLong(root["server_ts"]) ?? 0,
                null);
        }
    }

    private static long? ReadLong(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<long>(out var l)) return l;
        if (value.TryGetValue<int>(out var i)) return i;
        if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return (long)d;
        if (value.TryGetValue<string>(out var text) && long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)) return parsed;
        return null;
    }

    /// <summary>
    /// 云端单文件缩略图回传（POST /api/local/file_thumb，body {file_id,page,size,fmt,data(base64)}）；
    /// size 档位：p=640（下载后首页，仅首页）/ z=1024（打印收尾多页）；fmt 由渲染结果决定（如 png/jpeg）；
    /// 认证走最新头（401/403 自愈重试一次）；返回 success=true 才算成功，失败带后端 message/HTTP 码，不抛网络异常。
    /// </summary>
    public async Task<CloudThumbnailResult> UploadCloudThumbAsync(
        string fileId,
        int page,
        string size,
        string fmt,
        byte[] data,
        CancellationToken cancellationToken = default)
        => await UploadCloudThumbAsync(fileId, page, size, fmt, data, "", cancellationToken).ConfigureAwait(false);

    /// <summary>同上，允许 Markdown 传 engine（wkhtmltopdf/browser/pandoc）隔离预览缓存；size 含 t/p/z。</summary>
    public async Task<CloudThumbnailResult> UploadCloudThumbAsync(
        string fileId,
        int page,
        string size,
        string fmt,
        byte[] data,
        string engine,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileId)) return new CloudThumbnailResult(false, "缺少 file_id");
        if (page <= 0) return new CloudThumbnailResult(false, "page 必须为正整数");
        if (size is not ("t" or "p" or "z")) return new CloudThumbnailResult(false, "缩略图档位只能为 t / p / z");
        if (string.IsNullOrWhiteSpace(fmt)) return new CloudThumbnailResult(false, "缺少缩略图格式");
        if (data is null || data.Length == 0) return new CloudThumbnailResult(false, "缩略图数据为空");
        var payload = new JsonObject
        {
            ["file_id"] = fileId,
            ["page"] = page,
            ["size"] = size,
            ["fmt"] = fmt,
            ["data"] = Convert.ToBase64String(data),
        };
        var normalizedEngine = (engine ?? "").Trim().ToLowerInvariant();
        if (normalizedEngine is "wkhtmltopdf" or "browser" or "pandoc") payload["engine"] = normalizedEngine;
        return await PostThumbnailAsync("/api/local/file_thumb", payload, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 本地单缩略图回传（POST /api/local/order_thumb，body {order_number,name,page,fmt,data(base64)}）；
    /// 键只能是 (order_number, order_files.file_name)：不发 file_id、不发订单行 id、不发 original_name；
    /// name 原样交给服务端按 md5(name.strip().lower()) 归一，调用方必须传任务展示名（display_name / file_name）。
    /// </summary>
    public async Task<CloudThumbnailResult> UploadLocalOrderThumbAsync(
        string orderNumber,
        string fileName,
        int page,
        string fmt,
        byte[] data,
        CancellationToken cancellationToken = default)
    {
        var order = (orderNumber ?? "").Trim();
        if (order.Length == 0) return new CloudThumbnailResult(false, "缺少订单号");
        if (string.IsNullOrWhiteSpace(fileName)) return new CloudThumbnailResult(false, "缺少文件名（必须是 order_files.file_name）");
        if (page <= 0) return new CloudThumbnailResult(false, "page 必须为正整数");
        if (string.IsNullOrWhiteSpace(fmt)) return new CloudThumbnailResult(false, "缺少缩略图格式");
        if (data is null || data.Length == 0) return new CloudThumbnailResult(false, "缩略图数据为空");
        var payload = new JsonObject
        {
            ["order_number"] = order,
            ["name"] = fileName,
            ["page"] = page,
            ["fmt"] = fmt,
            ["data"] = Convert.ToBase64String(data),
        };
        // 首页若遇到 404「订单不存在」，多半是 /api/local_orders 仍在上报/刚提交完（离线补报与打印收尾并发）：
        // 对齐 Python cloud_client.upload_order_thumb_pages，短退避重试 2 次（1.5s → 3s）；其它失败立即返回。
        // 延迟可经构造函数注入，测试不真的等待。
        var delays = page == 1 ? LocalOrderThumbRetryDelays : Array.Empty<TimeSpan>();
        CloudThumbnailResult result;
        for (var attempt = 0; ; attempt++)
        {
            result = await PostThumbnailAsync("/api/local/order_thumb", payload, cancellationToken).ConfigureAwait(false);
            if (result.Success || result.Status != 404 || attempt >= delays.Length)
            {
                return result;
            }
            await _delay(delays[attempt], cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<CloudThumbnailResult> PostThumbnailAsync(string path, JsonObject payload, CancellationToken cancellationToken)
    {
        var uri = _apiBase + path;
        var (response, sendError) = await SendAuthorizedAsync(() =>
            new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            }, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return new CloudThumbnailResult(false, "HTTP 缩略图上传异常：" + sendError, 0);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException)
            {
                return new CloudThumbnailResult(false, "HTTP 缩略图响应读取失败：" + exception.Message, status);
            }

            JsonObject? root = null;
            try { root = JsonNode.Parse(text) as JsonObject; } catch (JsonException) { }
            if (!response.IsSuccessStatusCode || root is null || !(root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var ok) && ok))
            {
                var message = root?["message"] is JsonValue mv && mv.TryGetValue<string>(out var m) ? m : $"HTTP {(int)response.StatusCode}";
                return new CloudThumbnailResult(false, "HTTP 缩略图上传失败：" + message, status);
            }

            return new CloudThumbnailResult(true, null, status);
        }
    }

    /// <summary>重放离线 outbox：sent/failed 走实时通道回调（payload 原样并补 task_id），accepted/abandoned 走 HTTP。</summary>
    public async Task<CloudStatusReplaySummary> ReplayOutboxAsync(
        CloudStatusOutbox outbox,
        Func<CloudStatusItem, CancellationToken, Task<bool>> sendRealtime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(outbox);
        ArgumentNullException.ThrowIfNull(sendRealtime);
        return await outbox.ReplayAsync(async (item, token) =>
        {
            switch (item.Status)
            {
                case "sent":
                case "failed":
                {
                    if (item.Payload is null)
                    {
                        return CloudStatusSendOutcome.Rejected;
                    }

                    var payload = (JsonObject)item.Payload.DeepClone();
                    var hasTask = payload["task_id"] is JsonValue tv && tv.TryGetValue<int>(out var tid) && tid > 0;
                    if (!hasTask)
                    {
                        if (item.TaskId is not > 0)
                        {
                            return CloudStatusSendOutcome.Rejected;
                        }

                        payload["task_id"] = item.TaskId.Value;
                    }

                    var effective = item with { Payload = payload, TaskId = payload["task_id"]!.GetValue<int>() };
                    var delivered = await sendRealtime(effective, token).ConfigureAwait(false);
                    return delivered ? CloudStatusSendOutcome.Delivered : CloudStatusSendOutcome.Retry;
                }
                case "accepted":
                    return await PostAcceptOrderAsync(item.OrderId, token).ConfigureAwait(false);
                case "abandoned":
                    return await PostAbandonOrderAsync(item.OrderId, token).ConfigureAwait(false);
                default:
                    return CloudStatusSendOutcome.Rejected;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 发送带当前凭据头的请求；401/403（含 403 握手/HTTP 拒绝）则 recovery 只救一次，成功后用新头重试一次。
    /// 返回 null 响应+错误文本表示网络异常（交调用方决定 Retry）。
    /// </summary>
    private async Task<(HttpResponseMessage? Response, string? Error)> SendAuthorizedAsync(
        Func<HttpRequestMessage> buildRequest,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var request = buildRequest();
            foreach (var header in _recovery.BuildHeaders())
            {
                request.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception) when (exception is HttpRequestException or IOException or TaskCanceledException or InvalidOperationException)
            {
                return (null, exception.Message);
            }

            if ((int)response.StatusCode is 401 or 403 && attempt == 0)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                if (await _recovery.RecoverAsync(status, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                return (null, $"HTTP {status}（认证被拒，未重签）");
            }

            return (response, null);
        }

        return (null, "认证重签后重试仍失败");
    }

    /// <summary>W6 Agent 云端只读/归属调用：复用设备认证头（含 403 自愈）返回 JSON。</summary>
    public async Task<(bool Success, int Status, JsonObject? Body, string? Error)> CallAuthorizedJsonAsync(
        HttpMethod method, string relativePathAndQuery, JsonObject? body = null, CancellationToken cancellationToken = default)
    {
        var (response, sendError) = await SendAuthorizedAsync(() =>
        {
            var message = new HttpRequestMessage(method, _apiBase + relativePathAndQuery);
            if (body is not null) message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            return message;
        }, cancellationToken).ConfigureAwait(false);
        if (response is null) return (false, 0, null, sendError ?? "网络错误");
        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonObject? parsed = null;
            try { parsed = JsonNode.Parse(text) as JsonObject; }
            catch (JsonException) { }
            return (response.IsSuccessStatusCode, (int)response.StatusCode, parsed, response.IsSuccessStatusCode ? null : $"HTTP {(int)response.StatusCode}");
        }
    }

    /// <summary>
    /// 只读读取「安装包下载码」（GET /api/printer/dl/code，需管理员/超管令牌 scope）：
    /// 不创建、不轮换；任何失败都返回 Success=false + 中文说明，不抛业务异常。
    /// </summary>
    public async Task<CloudDownloadCodeResult> FetchDownloadCodeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var (ok, status, root, error) = await CallAuthorizedJsonAsync(
                HttpMethod.Get, "/api/printer/dl/code", null, cancellationToken).ConfigureAwait(false);
            if (!ok || root is null || !(root["success"] is JsonValue sv && sv.TryGetValue<bool>(out var success) && success))
            {
                var message = root?["message"] is JsonValue mv && mv.TryGetValue<string>(out var m) && m.Length > 0
                    ? m
                    : status == 401 || status == 403
                        ? $"当前设备令牌无权读取（HTTP {status}）；只有超级管理员在管理端可见。"
                        : error ?? (status > 0 ? $"HTTP {status}" : "网络错误");
                return new CloudDownloadCodeResult(false, "", "", "", false, "", message);
            }

            string S(string key) => root[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            var cosReady = root["cos_ready"] is JsonValue cv && cv.TryGetValue<bool>(out var cb) && cb;
            return new CloudDownloadCodeResult(
                true, S("code"), S("mode"), S("expires_at"), cosReady, S("github_url"), "");
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return new CloudDownloadCodeResult(false, "", "", "", false, "", exception.Message);
        }
    }
}

/// <summary>安装包下载码只读查询结果（成功时 Code 为带连字符的 8 位展示码）。</summary>
public sealed record CloudDownloadCodeResult(
    bool Success,
    string Code,
    string Mode,
    string ExpiresAt,
    bool CosReady,
    string GithubUrl,
    string Message)
{
    public string ValidityText => Mode switch
    {
        "permanent" => "永不过期",
        _ when ExpiresAt.Length > 0 => "有效期至 " + ExpiresAt,
        _ => "定期更换",
    };
}
