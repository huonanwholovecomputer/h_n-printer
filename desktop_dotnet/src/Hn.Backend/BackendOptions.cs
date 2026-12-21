using System.Globalization;

namespace Hn.Backend;

/// <summary>后端基础设施配置（不保存任何密钥；环境变量优先，默认最安全：调度只读关闭/内存上限 2GB/单转换槽）。</summary>
public sealed record BackendOptions
{
    public const long DefaultMemoryLimitBytes = 2L * 1024 * 1024 * 1024;

    public string DatabasePath { get; init; } = Path.Combine(AppContext.BaseDirectory, "data", "hn-backend.db");
    public string ConversionLockDirectory { get; init; } = Path.Combine(AppContext.BaseDirectory, "data", "locks");
    public int BusyTimeoutMs { get; init; } = 5000;
    public bool SchedulerEnabled { get; init; }
    public string SchedulerInstanceId { get; init; } = $"{Environment.MachineName}:{Environment.ProcessId}";
    public TimeSpan SchedulerInterval { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan SchedulerLeaseTtl { get; init; } = TimeSpan.FromMinutes(2);
    public long MemoryLimitBytes { get; init; } = DefaultMemoryLimitBytes;
    public int MaxConcurrentConversions { get; init; } = 1;
    public string ServiceVersion { get; init; } = ResolveVersion();
    public string PricingPath { get; init; } = "";
    public string RetentionConfigPath { get; init; } = "";
    public string AvatarDirectory { get; init; } = "";
    public string PublicBaseUrl { get; init; } = "";
    public string LoginTokenSecret { get; init; } = "";
    public string SuperAdminOpenId { get; init; } = "";
    public IReadOnlyList<string> AdminOpenIds { get; init; } = Array.Empty<string>();
    public string LegacyPrinterToken { get; init; } = "";
    public string WeChatAppId { get; init; } = "";
    public string WeChatAppSecret { get; init; } = "";
    public string UploadDirectory { get; init; } = "";
    public string FontDirectory { get; init; } = "";
    public long MaxUploadBytes { get; init; } = 64L * 1024 * 1024;
    public long UserQuotaBytes { get; init; } = 2048L * 1024 * 1024;
    public long PublisherQuotaBytes { get; init; } = 2048L * 1024 * 1024;
    public bool DownloadCosReady { get; init; }
    public bool DownloadChannelEnabled { get; init; } = true;
    public int DownloadDailyQuota { get; init; } = 30;
    public int DownloadTokenTtlSeconds { get; init; } = 600;
    public int DownloadTokenMaxHits { get; init; } = 12;
    public string DownloadBaseUrl { get; init; } = "";
    public string DownloadGithubUrl { get; init; } = "";
    public int DeviceOnlineTimeoutSeconds { get; init; } = 120;

    public static BackendOptions FromEnvironment(BackendOptions? baseline = null)
    {
        var o = baseline ?? new BackendOptions();
        var db = Environment.GetEnvironmentVariable("HN_BACKEND_DB_PATH");
        var lockDir = Environment.GetEnvironmentVariable("HN_BACKEND_LOCK_DIR");
        var enabled = Environment.GetEnvironmentVariable("HN_BACKEND_SCHEDULER_ENABLED");
        var instance = Environment.GetEnvironmentVariable("HN_BACKEND_SCHEDULER_INSTANCE_ID");
        var mem = Environment.GetEnvironmentVariable("HN_BACKEND_MEMORY_LIMIT_MB");
        var interval = Environment.GetEnvironmentVariable("HN_BACKEND_SCHEDULER_INTERVAL_SECONDS");
        var busy = Environment.GetEnvironmentVariable("HN_BACKEND_SQLITE_BUSY_TIMEOUT_MS");
        static string Env(string name) => Environment.GetEnvironmentVariable(name)?.Trim() ?? "";
        static IReadOnlyList<string> Csv(string raw) => raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        return o with
        {
            DatabasePath = string.IsNullOrWhiteSpace(db) ? o.DatabasePath : db.Trim(),
            ConversionLockDirectory = string.IsNullOrWhiteSpace(lockDir) ? o.ConversionLockDirectory : lockDir.Trim(),
            SchedulerEnabled = string.IsNullOrWhiteSpace(enabled) ? o.SchedulerEnabled : BoolLoose(enabled),
            SchedulerInstanceId = string.IsNullOrWhiteSpace(instance) ? o.SchedulerInstanceId : instance.Trim(),
            MemoryLimitBytes = long.TryParse(mem, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb) && mb > 0
                ? mb * 1024L * 1024L : o.MemoryLimitBytes,
            SchedulerInterval = double.TryParse(interval, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) && sec > 0
                ? TimeSpan.FromSeconds(sec) : o.SchedulerInterval,
            BusyTimeoutMs = int.TryParse(busy, NumberStyles.Integer, CultureInfo.InvariantCulture, out var bt) && bt > 0 ? bt : o.BusyTimeoutMs,
            PricingPath = Env("HN_BACKEND_PRICING_PATH") is { Length: > 0 } pp ? pp : o.PricingPath,
            RetentionConfigPath = Env("HN_BACKEND_RETENTION_CONFIG_PATH") is { Length: > 0 } rp ? rp : o.RetentionConfigPath,
            AvatarDirectory = Env("HN_BACKEND_AVATAR_DIR") is { Length: > 0 } ad ? ad : o.AvatarDirectory,
            PublicBaseUrl = Env("HN_BACKEND_PUBLIC_BASE_URL") is { Length: > 0 } pb ? pb : o.PublicBaseUrl,
            LoginTokenSecret = Env("HN_BACKEND_TOKEN_SECRET") is { Length: > 0 } ts ? ts : o.LoginTokenSecret,
            SuperAdminOpenId = Env("HN_BACKEND_SUPER_ADMIN_OPENID") is { Length: > 0 } sa ? sa : o.SuperAdminOpenId,
            AdminOpenIds = Csv(Env("HN_BACKEND_ADMIN_OPENIDS")) is { Count: > 0 } admins ? admins : o.AdminOpenIds,
            LegacyPrinterToken = Env("HN_BACKEND_LEGACY_PRINTER_TOKEN") is { Length: > 0 } lp ? lp : o.LegacyPrinterToken,
            WeChatAppId = Env("HN_BACKEND_WECHAT_APPID") is { Length: > 0 } wa ? wa : o.WeChatAppId,
            WeChatAppSecret = Env("HN_BACKEND_WECHAT_SECRET") is { Length: > 0 } ws ? ws : o.WeChatAppSecret,
            UploadDirectory = Env("HN_BACKEND_UPLOAD_DIR") is { Length: > 0 } ud ? ud : o.UploadDirectory,
            FontDirectory = Env("HN_BACKEND_FONT_DIR") is { Length: > 0 } fd ? fd : o.FontDirectory,
            DownloadCosReady = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HN_BACKEND_DL_COS_READY")) ? o.DownloadCosReady : BoolLoose(Environment.GetEnvironmentVariable("HN_BACKEND_DL_COS_READY")),
            DownloadChannelEnabled = string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HN_BACKEND_DL_ENABLED")) ? o.DownloadChannelEnabled : BoolLoose(Environment.GetEnvironmentVariable("HN_BACKEND_DL_ENABLED")),
            DownloadBaseUrl = Env("HN_BACKEND_DL_BASE_URL") is { Length: > 0 } du ? du : o.DownloadBaseUrl,
            DownloadGithubUrl = Env("HN_BACKEND_DL_GITHUB_URL") is { Length: > 0 } dg ? dg : o.DownloadGithubUrl,
        };
    }

    /// <summary>空路径按数据库同级目录补齐（仅本地/测试目录；密钥配置项绝不进入 health 输出）。</summary>
    public BackendOptions NormalizeDerivedPaths()
    {
        var dbDir = Path.GetDirectoryName(Path.GetFullPath(DatabasePath)) ?? AppContext.BaseDirectory;
        return this with
        {
            PricingPath = string.IsNullOrWhiteSpace(PricingPath) ? Path.Combine(dbDir, "pricing.json") : Path.GetFullPath(PricingPath),
            RetentionConfigPath = string.IsNullOrWhiteSpace(RetentionConfigPath) ? Path.Combine(dbDir, "retention_config.json") : Path.GetFullPath(RetentionConfigPath),
            AvatarDirectory = string.IsNullOrWhiteSpace(AvatarDirectory) ? Path.Combine(dbDir, "avatars") : Path.GetFullPath(AvatarDirectory),
            UploadDirectory = string.IsNullOrWhiteSpace(UploadDirectory) ? Path.Combine(dbDir, "uploads") : Path.GetFullPath(UploadDirectory),
            FontDirectory = string.IsNullOrWhiteSpace(FontDirectory) ? Path.Combine(dbDir, "fonts") : Path.GetFullPath(FontDirectory),
            PublicBaseUrl = (PublicBaseUrl ?? "").TrimEnd('/'),
            SuperAdminOpenId = (SuperAdminOpenId ?? "").Trim(),
            AdminOpenIds = (AdminOpenIds ?? Array.Empty<string>()).Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
            LoginTokenSecret = string.IsNullOrEmpty(LoginTokenSecret) ? Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)) : LoginTokenSecret,
        };
    }

    public static bool BoolLoose(string? raw)
    {
        var text = (raw ?? "").Trim().ToLowerInvariant();
        return text is "1" or "true" or "yes" or "on";
    }

    public static string ResolveVersion()
    {
        var info = typeof(BackendOptions).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info.Split('+', 2)[0];
        return typeof(BackendOptions).Assembly.GetName().Version?.ToString() ?? "0.0.0";
    }
}
