using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Hn.Desktop.Preferences;

/// <summary>单实例互斥守卫（命名 Mutex，按当前会话 Local\ 命名空间隔离）；TryAcquire 失败返回 null，不抛。</summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private Mutex? _mutex;

    private SingleInstanceGuard(Mutex mutex)
    {
        _mutex = mutex;
    }

    public static SingleInstanceGuard? TryAcquire(string mutexName)
    {
        if (string.IsNullOrWhiteSpace(mutexName)) throw new ArgumentException("mutex 名称不能为空", nameof(mutexName));
        Mutex mutex;
        try
        {
            mutex = new Mutex(initiallyOwned: false, mutexName);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException or ArgumentException)
        {
            return null;
        }

        var acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(0, false);
            }
            catch (AbandonedMutexException)
            {
                acquired = true; // 上一个实例崩溃：接管互斥体
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or UnauthorizedAccessException)
        {
            acquired = false;
        }

        if (!acquired)
        {
            mutex.Dispose();
            return null;
        }

        return new SingleInstanceGuard(mutex);
    }

    public void Dispose()
    {
        var mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null) return;
        try
        {
            mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 不是持有线程（例如跨线程 Dispose）：仍释放句柄，进程退出会释放所有权。
        }
        finally
        {
            mutex.Dispose();
        }
    }
}

/// <summary>
/// 单实例激活信号（命名 AutoReset Event）：第二实例 Signal 唤起第一实例的主窗口。
/// 监听在线程池后台线程；Dispose 取消并 join，避免残留线程。
/// </summary>
public sealed class SingleInstanceSignal : IDisposable
{
    private readonly EventWaitHandle _event;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private int _disposed;

    public SingleInstanceSignal(string eventName)
    {
        if (string.IsNullOrWhiteSpace(eventName)) throw new ArgumentException("事件名称不能为空", nameof(eventName));
        _event = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);
    }

    public void StartListening(Action onActivate)
    {
        ArgumentNullException.ThrowIfNull(onActivate);
        Thread thread;
        lock (_cts)
        {
            if (_thread is not null) throw new InvalidOperationException("单实例激活监听已启动");
            thread = new Thread(() =>
            {
                try
                {
                    while (!_cts.IsCancellationRequested)
                    {
                        if (_event.WaitOne(250))
                        {
                            try { onActivate(); } catch (Exception) { }
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                }
            })
            {
                IsBackground = true,
                Name = "hn-single-instance-signal",
            };
            _thread = thread;
        }

        thread.Start();
    }

    public static void Signal(string eventName)
    {
        try
        {
            using var handle = EventWaitHandle.OpenExisting(eventName);
            handle.Set();
        }
        catch (Exception exception) when (exception is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException or ArgumentException)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();
        _event.Set();
        var thread = Interlocked.Exchange(ref _thread, null);
        if (thread is not null && thread.IsAlive)
        {
            try { thread.Join(1000); } catch (Exception) { }
        }

        _event.Dispose();
        _cts.Dispose();
    }
}

/// <summary>
/// W4a 桌面日志文件（按天分文件、单文件 5MB 滚动、默认保留 30 天、追加前脱敏 token/URL 秘密）：
///   · `<dataDir>/logs/desktop-yyyy-MM-dd.log`，超过 5MB 滚到 `.1.log`/`.2.log`…（最多 9 个分卷）；
///   · 追加失败绝不抛（日志不影响主流程）；
///   · ScrubSecrets 清除 token= 查询参数、X-Printer-Token 头、cloud_token/cloud_device_token JSON 值与 URL userinfo 密码。
///   · 启动/退出清理超过 retentionDays 的日志文件。
/// </summary>
public static class DesktopLog
{
    public const int DefaultRetentionDays = 30;
    public const long MaxFileBytes = 5 * 1024 * 1024;
    public const int MaxRollingParts = 9;
    private static readonly object Gate = new();
    private static readonly Regex QueryToken = new(@"(?i)((?:^|[?&\s])(?:token|access_token|refresh_token)=)[^&\s""']+", RegexOptions.Compiled);
    private static readonly Regex HeaderToken = new(@"(?i)(X-Printer-Token\s*[:=]\s*)[^\s,;""']+", RegexOptions.Compiled);
    private static readonly Regex JsonToken = new(@"(?i)(""(?:cloud_token|cloud_device_token|device_token|token)""\s*:\s*"")[^""]*("")", RegexOptions.Compiled);
    private static readonly Regex UrlUserInfo = new(@"(?i)(https?://[^/\s:@]+:)[^@\s/]+@", RegexOptions.Compiled);

    public static string LogDirectory(string dataDirectory) =>
        Path.Combine(Path.GetFullPath(dataDirectory), "logs");

    public static string FileForDay(string dataDirectory, DateTimeOffset now) =>
        Path.Combine(LogDirectory(dataDirectory), "desktop-" + now.ToString("yyyy-MM-dd") + ".log");

    public static string ScrubSecrets(string? message)
    {
        if (string.IsNullOrEmpty(message)) return "";
        var text = QueryToken.Replace(message, "$1***");
        text = HeaderToken.Replace(text, "$1***");
        text = JsonToken.Replace(text, "$1***$2");
        text = UrlUserInfo.Replace(text, "$1***@");
        return text;
    }

    public static bool Append(string dataDirectory, string? message, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return false;
        try
        {
            var stamp = now ?? DateTimeOffset.Now;
            var clean = ScrubSecrets(message);
            var line = $"[{stamp:HH:mm:ss}] {clean}{Environment.NewLine}";
            var bytes = Encoding.UTF8.GetByteCount(line);
            lock (Gate)
            {
                var dir = LogDirectory(dataDirectory);
                Directory.CreateDirectory(dir);
                var path = FileForDay(dataDirectory, stamp);
                var target = path;
                if (File.Exists(target) && new FileInfo(target).Length + bytes > MaxFileBytes)
                {
                    target = RotatedPath(path);
                }

                File.AppendAllText(target, line, new UTF8Encoding(false));
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string RotatedPath(string basePath)
    {
        for (var index = 1; index <= MaxRollingParts; index++)
        {
            var candidate = basePath + "." + index;
            if (!File.Exists(candidate) || new FileInfo(candidate).Length < MaxFileBytes)
            {
                return candidate;
            }
        }

        return basePath + "." + MaxRollingParts; // 全部满：继续追加最后一个分卷，避免无限生成
    }

    public static IReadOnlyList<string> ListLogs(string dataDirectory)
    {
        try
        {
            var dir = LogDirectory(dataDirectory);
            if (!Directory.Exists(dir)) return Array.Empty<string>();
            return Directory.GetFiles(dir, "desktop-*.log*").OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Array.Empty<string>();
        }
    }

    public static long TotalBytes(string dataDirectory)
    {
        long total = 0;
        foreach (var file in ListLogs(dataDirectory))
        {
            try { total += new FileInfo(file).Length; } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        return total;
    }

    /// <summary>删除最后写入时间早于 now - retentionDays 的日志，返回删除个数（保留至少 1 天）。</summary>
    public static int Cleanup(string dataDirectory, DateTimeOffset? now = null, int retentionDays = DefaultRetentionDays)
    {
        var days = Math.Max(1, retentionDays);
        var cutoff = (now ?? DateTimeOffset.Now).UtcDateTime.AddDays(-days);
        var removed = 0;
        foreach (var file in ListLogs(dataDirectory))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }
}
