using System.Text;
using System.Text.Json;

namespace Hn.Agent.Client;

public sealed class AgentClientOptions
{
    /// <summary>agent_api.json 路径；null = %APPDATA%\HN打印工具\agent_api.json。</summary>
    public string? StateFile { get; set; }

    /// <summary>显式 base URL（自检/测试）；给了就不再读状态文件。</summary>
    public string? BaseUrl { get; set; }

    /// <summary>显式令牌（与 BaseUrl 配对使用）。</summary>
    public string? Token { get; set; }

    /// <summary>主程序被模态框挡住/加文件时最慢可达 60s（协议默认值）。</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 打印安全闸门。**默认关闭**：D1/D2 的自动化与日常开发一律不许出纸；
    /// 只有操作员显式设环境变量 <c>HN_AGENT_ALLOW_PRINT=1</c> 启动时才允许发
    /// <c>tabs.print</c>（D3 人工确认场景）。
    /// </summary>
    public bool AllowPrint { get; set; } =
        string.Equals(
            Environment.GetEnvironmentVariable("HN_AGENT_ALLOW_PRINT"),
            "1",
            StringComparison.Ordinal);

    public static string DefaultStateFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "HN打印工具",
        "agent_api.json");
}

/// <summary>
/// 本机 Python 主程序（HN打印工具）的回环 agent API 客户端。
///
/// 契约：<c>docs/智能助手控制接口.md</c>；POST <c>/api</c>，
/// 头 <c>X-Agent-Token</c>，体 <c>{"op":…,"params":…}</c>，回 <c>{"ok":true,"result":…}</c>。
///
/// 三条硬规矩：
///   · **不重试**（这是会出纸的操作端，重试 = 重复打印）；
///   · 每次调用重新读 <c>agent_api.json</c>（主程序重启后端口/令牌会变）；
///   · 任何失败都抛带 code 的 <see cref="AgentException"/>，绝不挂死。
/// </summary>
public sealed class AgentClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    private readonly HttpClient _http;
    private readonly AgentClientOptions _options;
    private readonly bool _ownsHttp;

    public AgentClient(AgentClientOptions? options = null, HttpMessageHandler? handler = null)
    {
        _options = options ?? new AgentClientOptions();
        if (handler is null)
        {
            // 回环 API 绝不能走系统/环境变量里的 HTTP(S)_PROXY：否则 127.0.0.1 会被
            // 送进代理然后连不上（本机常年有 127.0.0.1:7890 的代理变量）。
            _http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
            _ownsHttp = true;
        }
        else
        {
            _http = new HttpClient(handler, disposeHandler: false);
            _ownsHttp = false;
        }

        _http.Timeout = _options.RequestTimeout;
    }

    /// <summary>最近一次成功调用用到的状态（端口/版本），供界面显示。</summary>
    public AgentState? LastState { get; private set; }

    /// <summary>打印安全闸门是否打开（界面据此禁用「开始打印」并说明原因）。</summary>
    public bool PrintEnabled => _options.AllowPrint;

    public async Task<AgentStatus> StatusAsync(CancellationToken cancellationToken = default) =>
        await CallAsync<AgentStatus>(AgentOpNames.Status, null, cancellationToken).ConfigureAwait(false);

    public async Task<AgentTabList> TabsListAsync(CancellationToken cancellationToken = default) =>
        await CallAsync<AgentTabList>(AgentOpNames.TabsList, null, cancellationToken).ConfigureAwait(false);

    public async Task<AgentTabDetail> TabsGetAsync(string tab, CancellationToken cancellationToken = default) =>
        await CallAsync<AgentTabDetail>(
            AgentOpNames.TabsGet,
            new Dictionary<string, object?> { ["tab"] = tab },
            cancellationToken).ConfigureAwait(false);

    public async Task<string> TabsCreateAsync(
        bool switchTo = true,
        CancellationToken cancellationToken = default)
    {
        var result = await CallAsync<JsonElement>(
            AgentOpNames.TabsCreate,
            new Dictionary<string, object?> { ["switch"] = switchTo },
            cancellationToken).ConfigureAwait(false);
        return result.TryGetProperty("tab", out var tab) ? tab.GetString() ?? string.Empty : string.Empty;
    }

    public async Task<AgentTabBrief> TabsUpdateAsync(
        string tab,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?> { ["tab"] = tab };
        foreach (var pair in fields)
        {
            parameters[pair.Key] = pair.Value;
        }

        return await CallAsync<AgentTabBrief>(AgentOpNames.TabsUpdate, parameters, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentFilesAddResult> FilesAddAsync(
        string? tab,
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, object?>? options = null,
        bool newTab = false,
        bool switchTo = true,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["paths"] = paths,
            ["switch"] = switchTo,
        };
        if (!string.IsNullOrWhiteSpace(tab))
        {
            parameters["tab"] = tab;
        }

        if (newTab)
        {
            parameters["new_tab"] = true;
        }

        if (options is { Count: > 0 })
        {
            parameters["options"] = options;
        }

        return await CallAsync<AgentFilesAddResult>(AgentOpNames.FilesAdd, parameters, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentJob> FilesUpdateAsync(
        string tab,
        int index,
        IReadOnlyDictionary<string, object?> fields,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["tab"] = tab,
            ["index"] = index,
        };
        foreach (var pair in fields)
        {
            parameters[pair.Key] = pair.Value;
        }

        return await CallAsync<AgentJob>(AgentOpNames.FilesUpdate, parameters, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AgentFilesRemoveResult> FilesRemoveAsync(
        string tab,
        int index,
        CancellationToken cancellationToken = default) =>
        await CallAsync<AgentFilesRemoveResult>(
            AgentOpNames.FilesRemove,
            new Dictionary<string, object?> { ["tab"] = tab, ["index"] = index },
            cancellationToken).ConfigureAwait(false);

    /// <summary>挪动文件：target / delta(-1,1) / position(top,bottom) 三选一。</summary>
    public async Task<AgentReorderResult> FilesReorderAsync(
        string tab,
        int index,
        int? target = null,
        int? delta = null,
        string? position = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["tab"] = tab,
            ["index"] = index,
        };
        if (target is not null)
        {
            parameters["target"] = target;
        }

        if (delta is not null)
        {
            parameters["delta"] = delta;
        }

        if (!string.IsNullOrWhiteSpace(position))
        {
            parameters["position"] = position;
        }

        return await CallAsync<AgentReorderResult>(AgentOpNames.FilesReorder, parameters, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>开始打印：**必须显式 confirm**（会真的出纸），且安全闸门要打开。</summary>
    public async Task<AgentPrintResult> PrintAsync(
        string tab,
        CancellationToken cancellationToken = default)
    {
        if (!_options.AllowPrint)
        {
            // 本地拒绝：一个请求都不发。自动化/日常开发不得出纸（2026-12-12 冲刺红线）。
            throw new AgentException(
                AgentErrorCodes.PrintDisabled,
                "打印安全闸门未打开：C# 操作端默认不允许出纸（设 HN_AGENT_ALLOW_PRINT=1 后重启才可用）");
        }

        return await CallAsync<AgentPrintResult>(
            AgentOpNames.TabsPrint,
            new Dictionary<string, object?> { ["tab"] = tab, ["confirm"] = true },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>发一条 op 并反序列化 result；失败抛 <see cref="AgentException"/>。</summary>
    public async Task<T> CallAsync<T>(
        string op,
        object? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(op))
        {
            throw new ArgumentException("op must not be empty", nameof(op));
        }

        var connection = ResolveConnection();
        var body = JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["op"] = op,
                ["params"] = parameters ?? new Dictionary<string, object?>(),
            },
            JsonOptions);

        using var request = new HttpRequestMessage(HttpMethod.Post, connection.BaseUrl + "/api")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("X-Agent-Token", connection.Token);

        HttpResponseMessage response;
        string text;
        int status;
        try
        {
            using (response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false))
            {
                status = (int)response.StatusCode;
                text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AgentException(
                AgentErrorCodes.Timeout,
                $"主程序 {_options.RequestTimeout.TotalSeconds:0}s 内没有响应（可能被模态框挡住或正在打印）",
                inner: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new AgentException(
                AgentErrorCodes.NotRunning,
                $"连不上本机主程序（{connection.BaseUrl}）：程序没开、控制接口关了，或端口已变",
                inner: exception);
        }

        using var document = ParseEnvelope(op, text, status);
        var root = document.RootElement;
        var ok = root.TryGetProperty("ok", out var okElement) && okElement.ValueKind == JsonValueKind.True;
        if (!ok)
        {
            var code = "unknown";
            var message = $"agent API 调用失败（{response.StatusCode}）";
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                if (error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.String)
                {
                    code = codeElement.GetString() ?? code;
                }

                if (error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
                {
                    message = messageElement.GetString() ?? message;
                }
            }

            throw new AgentException(code, message, (int)response.StatusCode);
        }

        if (!root.TryGetProperty("result", out var resultElement))
        {
            throw new AgentException("internal", "agent API 的 ok:true 响应里没有 result", (int)response.StatusCode);
        }

        T? value;
        try
        {
            value = resultElement.Deserialize<T>(JsonOptions);
        }
        catch (JsonException exception)
        {
            // 主程序返回了与契约不符的 result：也必须是带 code 的 AgentException，
            // 不能让 JsonException 冒到 UI 线程把操作端打死。
            throw new AgentException(
                "internal",
                $"{op}：result 与契约不符（{exception.Message}）：{Trim(resultElement.GetRawText())}",
                (int)response.StatusCode,
                exception);
        }

        if (value is null)
        {
            throw new AgentException("internal", $"无法解析 {op} 的 result", (int)response.StatusCode);
        }

        LastState = connection.State;
        return value;
    }

    /// <summary>读取 agent_api.json；文件缺失/不可用 ⇒ <c>not_running</c>。</summary>
    public static AgentState ReadState(string? stateFile = null)
    {
        var path = stateFile ?? AgentClientOptions.DefaultStateFile;
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (FileNotFoundException)
        {
            throw new AgentException(
                AgentErrorCodes.NotRunning,
                $"找不到 {path}（Python 主程序没运行，或控制接口没启用）");
        }
        catch (DirectoryNotFoundException)
        {
            throw new AgentException(
                AgentErrorCodes.NotRunning,
                $"找不到 {path}（Python 主程序没运行，或控制接口没启用）");
        }
        catch (IOException exception)
        {
            throw new AgentException(
                AgentErrorCodes.NotRunning,
                $"读取 {path} 失败：{exception.Message}",
                inner: exception);
        }

        AgentState? state;
        try
        {
            state = JsonSerializer.Deserialize<AgentState>(text, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new AgentException(AgentErrorCodes.BadState, $"{path} 不是合法 JSON：{exception.Message}", inner: exception);
        }

        if (state is null)
        {
            throw new AgentException(AgentErrorCodes.BadState, $"{path} 内容为空");
        }

        if (!state.IsUsable)
        {
            throw new AgentException(
                AgentErrorCodes.NotRunning,
                $"{path} 里没有可用的端口/令牌（enabled={state.Enabled}, port={state.Port}, token 长度={state.Token.Length}）");
        }

        return state;
    }

    private sealed record Connection(string BaseUrl, string Token, AgentState? State);

    private Connection ResolveConnection()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl) && !string.IsNullOrWhiteSpace(_options.Token))
        {
            return new Connection(_options.BaseUrl.TrimEnd('/'), _options.Token, null);
        }

        var state = ReadState(_options.StateFile);
        return new Connection($"http://127.0.0.1:{state.Port}", state.Token, state);
    }

    private static JsonDocument ParseEnvelope(string op, string text, int status)
    {
        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new AgentException(
                "internal",
                $"{op}：响应不是合法 JSON（HTTP {status}）：{Trim(text)}",
                status,
                exception);
        }
    }

    private static string Trim(string text) =>
        text.Length <= 200 ? text : text[..200] + "…";

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
