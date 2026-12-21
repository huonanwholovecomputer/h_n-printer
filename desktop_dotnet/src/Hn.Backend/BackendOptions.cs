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
