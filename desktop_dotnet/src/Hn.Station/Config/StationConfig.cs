using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hn.Station;

/// <summary>
/// 站点配置加载 / 保存（与 Python local_print_tool/station/config.py 对齐）。
/// 路径约定：
/// - data_dir 相对路径按「配置文件所在目录」解析（未设置 ConfigPath 时按当前工作目录）；
/// - files/ 预留下载/转换；dryrun/ 放 dry-run PDF；logs/ 预留；
/// - 账本固定为 &lt;data_dir&gt;/station_ledger.sqlite3。
/// 校验失败/类型错误/非法 JSON 抛 ArgumentException；文件不存在抛 FileNotFoundException。
/// </summary>
public sealed class StationConfig
{
    public const string DefaultConfigName = "station_config.json";
    public const string DefaultStationId = "STATION-T3-DRYRUN";
    public const string DefaultToken = "CHANGE-ME-LOCAL-TOKEN";
    public const string DefaultApiUrl = "http://127.0.0.1:5000";

    private static readonly HashSet<string> LogLevels = new(StringComparer.Ordinal)
    {
        "DEBUG", "INFO", "WARNING", "ERROR", "CRITICAL",
    };

    private static readonly HashSet<string> Papers = new(StringComparer.Ordinal)
    {
        "", "A4", "A3", "A5", "LETTER", "LEGAL", "B5",
    };

    private static readonly HashSet<string> DuplexModes = new(StringComparer.Ordinal)
    {
        "none", "auto", "manual",
    };

    private static readonly JsonSerializerOptions SaveJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
    };

    private static readonly JsonDocumentOptions LoadJsonOptions = new()
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64,
    };

    public string StationId { get; set; } = "";
    public string StationName { get; set; } = "";
    public string ApiUrl { get; set; } = DefaultApiUrl;
    public string Token { get; set; } = "";
    public bool DryRun { get; set; } = true;
    public string DataDir { get; set; } = "data";
    public double PollIntervalSeconds { get; set; } = 5.0;
    public double HttpTimeoutSeconds { get; set; } = 10.0;
    public int MaxTasksPerPoll { get; set; } = 1;
    public string PullPath { get; set; } = "/api/pull_queued_orders";
    public string EventPath { get; set; } = "/api/station/event";
    public bool AllowRemote { get; set; } = false;
    public string LogLevel { get; set; } = "INFO";
    public string PrinterName { get; set; } = "";
    public string Paper { get; set; } = "A4";
    public string DuplexMode { get; set; } = "none";
    public bool AutoStart { get; set; } = true;
    public bool SecondRotate180 { get; set; } = true;

    /// <summary>运行时由 Load()/Save() 填充；不写进 JSON。</summary>
    public string ConfigPath { get; set; } = "";

    // ------------------------------------------------------------------ 路径

    private static string ExpandUser(string value)
    {
        if (value == "~")
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, value[2..]);
        }
        return value;
    }

    public string DataDirPath
    {
        get
        {
            var raw = ExpandUser(DataDir ?? "");
            if (!Path.IsPathFullyQualified(raw))
            {
                var baseDir = string.IsNullOrEmpty(ConfigPath)
                    ? Environment.CurrentDirectory
                    : Path.GetDirectoryName(Path.GetFullPath(ConfigPath)) ?? Environment.CurrentDirectory;
                raw = Path.Combine(baseDir, raw);
            }
            return Path.GetFullPath(raw);
        }
    }

    public string FilesDir => Path.Combine(DataDirPath, "files");

    public string DryrunDir => Path.Combine(DataDirPath, "dryrun");

    public string LogsDir => Path.Combine(DataDirPath, "logs");

    public string LedgerPath => Path.Combine(DataDirPath, "station_ledger.sqlite3");

    public void EnsureDirs()
    {
        foreach (var path in new[] { DataDirPath, FilesDir, DryrunDir, LogsDir })
        {
            Directory.CreateDirectory(path);
        }
    }

    // ------------------------------------------------------------------ JSON

    public JsonObject ToJsonObject() => new()
    {
        ["station_id"] = StationId,
        ["station_name"] = StationName,
        ["api_url"] = ApiUrl,
        ["token"] = Token,
        ["dry_run"] = DryRun,
        ["data_dir"] = DataDir,
        ["poll_interval_seconds"] = PollIntervalSeconds,
        ["http_timeout_seconds"] = HttpTimeoutSeconds,
        ["max_tasks_per_poll"] = MaxTasksPerPoll,
        ["pull_path"] = PullPath,
        ["event_path"] = EventPath,
        ["allow_remote"] = AllowRemote,
        ["log_level"] = LogLevel,
        ["printer_name"] = PrinterName,
        ["paper"] = Paper,
        ["duplex_mode"] = DuplexMode,
        ["auto_start"] = AutoStart,
        ["second_rotate_180"] = SecondRotate180,
    };

    public static StationConfig FromJsonObject(JsonObject? obj, string configPath = "")
    {
        if (obj is null)
        {
            throw new ArgumentException("配置顶层必须是 JSON 对象");
        }
        var cfg = new StationConfig
        {
            StationId = ReadString(obj, "station_id", ""),
            StationName = ReadString(obj, "station_name", ""),
            ApiUrl = ReadString(obj, "api_url", DefaultApiUrl),
            Token = ReadString(obj, "token", ""),
            DryRun = ReadBool(obj, "dry_run", true),
            DataDir = ReadString(obj, "data_dir", "data"),
            PollIntervalSeconds = ReadDouble(obj, "poll_interval_seconds", 5.0),
            HttpTimeoutSeconds = ReadDouble(obj, "http_timeout_seconds", 10.0),
            MaxTasksPerPoll = ReadInt(obj, "max_tasks_per_poll", 1),
            PullPath = ReadString(obj, "pull_path", "/api/pull_queued_orders"),
            EventPath = ReadString(obj, "event_path", "/api/station/event"),
            AllowRemote = ReadBool(obj, "allow_remote", false),
            LogLevel = ReadString(obj, "log_level", "INFO"),
            PrinterName = ReadString(obj, "printer_name", ""),
            Paper = ReadString(obj, "paper", "A4"),
            DuplexMode = ReadString(obj, "duplex_mode", "none"),
            AutoStart = ReadBool(obj, "auto_start", true),
            SecondRotate180 = ReadBool(obj, "second_rotate_180", true),
            ConfigPath = string.IsNullOrEmpty(configPath) ? "" : Path.GetFullPath(configPath),
        };
        return cfg;
    }

    private static string ReadString(JsonObject obj, string key, string defaultValue)
    {
        if (!obj.TryGetPropertyValue(key, out var node)) return defaultValue;
        if (!JsonNodeHelpers.TryGetString(node, out var value))
        {
            throw new ArgumentException($"配置项 {key} 必须是字符串");
        }
        return value;
    }

    private static bool ReadBool(JsonObject obj, string key, bool defaultValue)
    {
        if (!obj.TryGetPropertyValue(key, out var node)) return defaultValue;
        if (!JsonNodeHelpers.TryGetBool(node, out var value))
        {
            throw new ArgumentException($"配置项 {key} 必须是布尔值 true/false");
        }
        return value;
    }

    private static double ReadDouble(JsonObject obj, string key, double defaultValue)
    {
        if (!obj.TryGetPropertyValue(key, out var node)) return defaultValue;
        if (!JsonNodeHelpers.TryGetDouble(node, out var value))
        {
            throw new ArgumentException($"配置项 {key} 必须是数字");
        }
        return value;
    }

    private static int ReadInt(JsonObject obj, string key, int defaultValue)
    {
        if (!obj.TryGetPropertyValue(key, out var node)) return defaultValue;
        if (!JsonNodeHelpers.TryGetInt(node, out var value))
        {
            throw new ArgumentException($"配置项 {key} 必须是整数");
        }
        return value;
    }

    /// <summary>默认配置路径：可执行文件所在目录/station_config.json（CLI 默认口径）。</summary>
    public static string DefaultConfigPath() =>
        Path.Combine(AppContext.BaseDirectory, DefaultConfigName);

    public static StationConfig Load(string? path = null)
    {
        var target = Path.GetFullPath(path ?? DefaultConfigPath());
        if (!File.Exists(target))
        {
            throw new FileNotFoundException($"配置文件不存在：{target}", target);
        }
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(target));
        }
        catch (DecoderFallbackException ex)
        {
            throw new ArgumentException($"配置文件不是合法 UTF-8（{target}）：{ex.Message}", ex);
        }
        if (text.Length > 0 && text[0] == '\uFEFF')
        {
            text = text[1..];
        }
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text, nodeOptions: null, documentOptions: LoadJsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new ArgumentException($"配置文件不是合法 JSON（{target}）：{ex.Message}", ex);
        }
        if (parsed is not JsonObject obj)
        {
            throw new ArgumentException("配置顶层必须是 JSON 对象");
        }
        var cfg = FromJsonObject(obj, target);
        cfg.Validate();
        return cfg;
    }

    /// <summary>校验后原子保存（临时文件 + fsync + replace），返回解析后的绝对路径。</summary>
    public string Save(string? path = null)
    {
        var target = path ?? (string.IsNullOrEmpty(ConfigPath) ? DefaultConfigPath() : ConfigPath);
        target = Path.GetFullPath(target);
        Validate();
        var dir = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        var json = ToJsonObject().ToJsonString(SaveJsonOptions) + "\n";
        var tmp = target + ".tmp";
        try
        {
            var bytes = new UTF8Encoding(false).GetBytes(json);
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch
            {
                // 清理失败不覆盖原始异常
            }
            throw;
        }
        ConfigPath = target;
        return target;
    }

    // ------------------------------------------------------------------ 校验

    /// <summary>回环主机：localhost / localhost. / ::1 / 回环 IP；支持方括号 IPv6。</summary>
    public static bool IsLoopbackHost(string? host)
    {
        var value = (host ?? "").Trim().ToLowerInvariant();
        if (value is "localhost" or "localhost.") return true;
        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            value = value[1..^1];
        }
        if (value == "::1") return true;
        return IPAddress.TryParse(value, out var ip) && IPAddress.IsLoopback(ip);
    }

    private void ValidateApiUrl()
    {
        var url = ApiUrl ?? "";
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0)
        {
            throw new ArgumentException("api_url 必须是 http:// 或 https:// 地址");
        }
        var scheme = url[..schemeEnd].ToLowerInvariant();
        if (scheme != "http" && scheme != "https")
        {
            throw new ArgumentException("api_url 必须是 http:// 或 https:// 地址");
        }
        var rest = url[(schemeEnd + 3)..];

        var hashIndex = rest.IndexOf('#');
        if (hashIndex >= 0 && hashIndex < rest.Length - 1)
        {
            throw new ArgumentException("api_url 不允许带 query/fragment");
        }
        var queryIndex = rest.IndexOf('?');
        if (queryIndex >= 0)
        {
            var queryEnd = hashIndex > queryIndex ? hashIndex : rest.Length;
            if (queryEnd > queryIndex + 1)
            {
                throw new ArgumentException("api_url 不允许带 query/fragment");
            }
        }

        var authorityEnd = rest.IndexOfAny(new[] { '/', '?', '#' });
        var authority = authorityEnd < 0 ? rest : rest[..authorityEnd];
        if (authority.Length == 0)
        {
            throw new ArgumentException("api_url 缺少主机名");
        }
        var at = authority.LastIndexOf('@');
        var hostPort = at >= 0 ? authority[(at + 1)..] : authority;
        string host;
        if (hostPort.StartsWith('['))
        {
            var close = hostPort.IndexOf(']');
            if (close <= 1)
            {
                throw new ArgumentException("api_url 缺少主机名");
            }
            host = hostPort[1..close];
        }
        else
        {
            var colon = hostPort.IndexOf(':');
            host = colon >= 0 ? hostPort[..colon] : hostPort;
        }
        if (host.Length == 0)
        {
            throw new ArgumentException("api_url 缺少主机名");
        }
        if (!AllowRemote && !IsLoopbackHost(host))
        {
            throw new ArgumentException(
                "T3 默认只允许回环地址（127.0.0.1 / localhost / ::1）；生产部署请显式把 allow_remote 设为 true");
        }
    }

    public void Validate()
    {
        if (!StationIds.IsValidStationId(StationId))
        {
            throw new ArgumentException("station_id 必须是 1–64 位字母/数字/_.:-（示例 STATION-A-7f3c9d21）");
        }
        if (string.IsNullOrWhiteSpace(Token))
        {
            throw new ArgumentException("token 不能为空");
        }
        ValidateApiUrl();
        if (string.IsNullOrWhiteSpace(DataDir))
        {
            throw new ArgumentException("data_dir 不能为空");
        }
        if (!(PollIntervalSeconds >= 0.05 && PollIntervalSeconds <= 3600.0))
        {
            throw new ArgumentException("poll_interval_seconds 必须在 0.05..3600 之间");
        }
        if (!(HttpTimeoutSeconds >= 0.1 && HttpTimeoutSeconds <= 300.0))
        {
            throw new ArgumentException("http_timeout_seconds 必须在 0.1..300 之间");
        }
        if (MaxTasksPerPoll < 1 || MaxTasksPerPoll > 100)
        {
            throw new ArgumentException("max_tasks_per_poll 必须在 1..100 之间");
        }
        foreach (var (label, value) in new[] { ("pull_path", PullPath), ("event_path", EventPath) })
        {
            if (value is null || !value.StartsWith('/') ||
                value.Contains("://", StringComparison.Ordinal) ||
                value.Contains('?'))
            {
                throw new ArgumentException($"{label} 必须是以 / 开头的纯路径");
            }
        }
        var level = (LogLevel ?? "").Trim().ToUpperInvariant();
        if (!LogLevels.Contains(level))
        {
            throw new ArgumentException("log_level 必须是 CRITICAL/DEBUG/ERROR/INFO/WARNING 之一");
        }
        LogLevel = level;
        PrinterName = (PrinterName ?? "").Trim();
        Paper = (Paper ?? "").Trim().ToUpperInvariant();
        if (!Papers.Contains(Paper))
        {
            throw new ArgumentException("paper 必须是 A3/A4/A5/B5/LEGAL/LETTER 之一");
        }
        DuplexMode = (DuplexMode ?? "").Trim().ToLowerInvariant();
        if (DuplexMode.Length == 0) DuplexMode = "none";
        if (!DuplexModes.Contains(DuplexMode))
        {
            throw new ArgumentException("duplex_mode 必须是 none/auto/manual 之一");
        }
        AutoStart = AutoStart;
        SecondRotate180 = SecondRotate180;
        if (!DryRun && string.IsNullOrEmpty(PrinterName))
        {
            throw new ArgumentException(
                "dry_run=false（真机打印）必须配置 printer_name（Windows 打印队列名）；" +
                "先在主机上确认 Get-Printer 的 Name，不要留空赌默认打印机");
        }
    }
}
