using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hn.LocalServer;
using Hn.Persistence;

namespace Hn.Desktop.Preferences;

/// <summary>
/// 单实例互斥守卫（当前会话 Local\ 命名空间）：使用命名 Semaphore 而非 Mutex。
/// Windows Mutex 所有权绑定获取线程，async 续体换线程 Dispose 时无法释放；Semaphore 获取/释放均任意线程，
/// 进程崩溃关闭句柄后对象自动回收。TryAcquire 失败返回 null，不抛。
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    private Semaphore? _semaphore;

    private SingleInstanceGuard(Semaphore semaphore)
    {
        _semaphore = semaphore;
    }

    public static SingleInstanceGuard? TryAcquire(string mutexName)
    {
        if (string.IsNullOrWhiteSpace(mutexName)) throw new ArgumentException("mutex 名称不能为空", nameof(mutexName));
        Semaphore semaphore;
        try
        {
            semaphore = new Semaphore(1, 1, mutexName);
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException or ArgumentException)
        {
            return null;
        }

        var acquired = false;
        try { acquired = semaphore.WaitOne(0, false); }
        catch (Exception exception) when (exception is ObjectDisposedException or UnauthorizedAccessException) { acquired = false; }

        if (!acquired)
        {
            semaphore.Dispose();
            return null;
        }

        return new SingleInstanceGuard(semaphore);
    }

    public void Dispose()
    {
        var semaphore = Interlocked.Exchange(ref _semaphore, null);
        if (semaphore is null) return;
        try
        {
            semaphore.Release();
        }
        catch (ApplicationException)
        {
            // 信号计数已由别处恢复：仍释放句柄。
        }
        finally
        {
            semaphore.Dispose();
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
/// Python 4.9.x 单实例命名对象的 Win32 互操作（对齐 <c>single_instance.py</c>）。
///   · 互斥体只判“对象是否存在”（CreateMutexW + ERROR_ALREADY_EXISTS），不要求拥有所有权；
///   · 临时探测句柄在 finally 中立即 CloseHandle，绝不留下自锁；
///   · 持有时同样以 bInitialOwner=false 打开命名 Mutex 句柄，进程存活期间保持句柄即可阻止新版 Python；
///   · 事件只在 OpenEventW(EVENT_MODIFY_STATE) 成功时 SetEvent，失败静默（尽力而为）。
/// </summary>
public static class PythonInstanceInterop
{
    public const string MutexObjectPrefix = "HN_Print_Tool_SingleInstance_Mutex";
    public const string EventObjectPrefix = "HN_Print_Tool_SingleInstance_Event";
    public const string LegacyMutexName = @"Local\HN_Print_Tool_SingleInstance_Mutex";
    public const string LegacyEventName = @"Local\HN_Print_Tool_SingleInstance_Event";
    public const int ErrorAlreadyExists = 183;
    private const uint EventModifyState = 0x0002;

    private static readonly Lazy<string> SidSuffix = new(ComputeUserSidSuffix);

    public static string UserSidSuffix => SidSuffix.Value;

    /// <summary>默认探测目标：Python 先尝试 Global\SID，再 Local\SID，并兼容旧版 Local legacy。</summary>
    public static IReadOnlyList<string> DefaultProbeMutexNames => new[]
    {
        $@"Global\{MutexObjectPrefix}_{UserSidSuffix}",
        $@"Local\{MutexObjectPrefix}_{UserSidSuffix}",
        LegacyMutexName,
    };

    /// <summary>C# 持有时必须覆盖 legacy + SID Local；Global 尝试失败（权限）忽略。</summary>
    public static IReadOnlyList<string> DefaultHoldMutexNames => new[]
    {
        LegacyMutexName,
        $@"Local\{MutexObjectPrefix}_{UserSidSuffix}",
        $@"Global\{MutexObjectPrefix}_{UserSidSuffix}",
    };

    public static IReadOnlyList<string> DefaultFrontEventNames => new[]
    {
        $@"Local\{EventObjectPrefix}_{UserSidSuffix}",
        $@"Global\{EventObjectPrefix}_{UserSidSuffix}",
        LegacyEventName,
    };

    /// <summary>SID 去横线取后 16 位；取不到时回落 u + sha256("USERNAME@USERDOMAIN")[:12]，与 Python 一致。</summary>
    public static string ComputeUserSidSuffix()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value;
            if (!string.IsNullOrEmpty(sid))
            {
                var compact = sid.Replace("-", string.Empty);
                if (compact.Length > 0)
                {
                    return compact.Length <= 16 ? compact : compact[^16..];
                }
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // 回落用户名@域哈希（与 Python 的 except 分支一致）。
        }

        var userName = Environment.GetEnvironmentVariable("USERNAME") ?? string.Empty;
        var userDomain = Environment.GetEnvironmentVariable("USERDOMAIN") ?? string.Empty;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(userName + "@" + userDomain)))
            .ToLowerInvariant();
        return "u" + hash[..12];
    }

    /// <summary>临时创建/打开命名 Mutex 探测是否已存在；句柄一定立即关闭，不留自锁。</summary>
    public static bool ProbeMutexExists(string mutexName)
    {
        if (string.IsNullOrWhiteSpace(mutexName))
        {
            return false;
        }

        Marshal.SetLastPInvokeError(0);
        var handle = CreateMutexW(IntPtr.Zero, false, mutexName);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return Marshal.GetLastPInvokeError() == ErrorAlreadyExists;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    public static bool ProbeAny(IEnumerable<string>? mutexNames)
    {
        if (mutexNames is null)
        {
            return false;
        }

        foreach (var name in mutexNames)
        {
            if (!string.IsNullOrWhiteSpace(name) && ProbeMutexExists(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>向 Python 前端 Event 发信号（尽力而为，返回成功 SetEvent 的个数）。</summary>
    public static int SignalEvents(IEnumerable<string>? eventNames)
    {
        if (eventNames is null)
        {
            return 0;
        }

        var signalled = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in eventNames)
        {
            if (string.IsNullOrWhiteSpace(name) || !seen.Add(name))
            {
                continue;
            }

            var handle = OpenEventW(EventModifyState, false, name);
            if (handle == IntPtr.Zero)
            {
                continue;
            }

            try
            {
                if (SetEvent(handle))
                {
                    signalled++;
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        return signalled;
    }

    /// <summary>尝试创建/打开并持有命名 Mutex；返回 0 表示 API 失败，alreadyExists 表示已被占用。</summary>
    internal static IntPtr TryCreateMutex(string name, out bool alreadyExists)
    {
        alreadyExists = false;
        if (string.IsNullOrWhiteSpace(name))
        {
            return IntPtr.Zero;
        }

        Marshal.SetLastPInvokeError(0);
        var handle = CreateMutexW(IntPtr.Zero, false, name);
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        alreadyExists = Marshal.GetLastPInvokeError() == ErrorAlreadyExists;
        return handle;
    }

    internal static void CloseHandle(IntPtr handle)
    {
        if (handle != IntPtr.Zero)
        {
            CloseHandleNative(handle);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, [MarshalAs(UnmanagedType.Bool)] bool bInitialOwner, string lpName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenEventW(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", EntryPoint = "CloseHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandleNative(IntPtr hObject);
}

/// <summary>一组可注入的 Python 单实例命名对象（默认使用生产名称，测试用唯一 tag 名称避免锁住真实对象）。</summary>
public sealed record PythonInstanceNames(
    IReadOnlyList<string> ProbeMutexNames,
    IReadOnlyList<string> HoldMutexNames,
    IReadOnlyList<string> FrontEventNames)
{
    public static PythonInstanceNames Default => new(
        PythonInstanceInterop.DefaultProbeMutexNames,
        PythonInstanceInterop.DefaultHoldMutexNames,
        PythonInstanceInterop.DefaultFrontEventNames);

    /// <summary>测试/隔离模式：所有对象名带唯一 tag，不会触碰生产 Python/C# 单实例对象。</summary>
    public static PythonInstanceNames ForTests(string tag)
    {
        var raw = string.IsNullOrWhiteSpace(tag) ? Guid.NewGuid().ToString("N") : tag;
        var safe = new string(raw.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        var baseName = "HN_Print_Tool_Test_" + safe;
        var suffix = PythonInstanceInterop.UserSidSuffix;
        var mutexLocal = $@"Local\{baseName}_Mutex_{suffix}";
        var mutexLegacy = $@"Local\{baseName}_Legacy_Mutex";
        var mutexGlobal = $@"Global\{baseName}_Mutex_{suffix}";
        return new PythonInstanceNames(
            new[] { mutexLocal, mutexLegacy, mutexGlobal },
            new[] { mutexLegacy, mutexLocal, mutexGlobal },
            new[] { $@"Local\{baseName}_Event_{suffix}", $@"Global\{baseName}_Event_{suffix}", $@"Local\{baseName}_Legacy_Event" });
    }
}

/// <summary>
/// 与 Python 4.9.x 互斥的单实例适配器：
///   · <see cref="IsOtherInstanceRunning"/> 只做临时探测（不持锁）；
///   · <see cref="TryAcquire"/> 先探测，占用时向 Python 前端事件发信号并返回 false；
///     未占用时持有 legacy + SID Local（Global 尽力）Mutex 句柄，直到 Dispose；
///   · Dispose 直接 CloseHandle（不 ReleaseMutex、不依赖线程亲和），跨线程安全且幂等。
/// </summary>
public sealed class LegacyPythonSingleInstance : IDisposable
{
    private readonly PythonInstanceNames _names;
    private readonly object _sync = new();
    private readonly List<(string Name, IntPtr Handle)> _held = new();
    private bool _disposed;

    public LegacyPythonSingleInstance(PythonInstanceNames? names = null)
    {
        _names = names ?? PythonInstanceNames.Default;
    }

    public PythonInstanceNames Names => _names;

    public IReadOnlyList<string> HeldMutexNames
    {
        get
        {
            lock (_sync)
            {
                return _held.Select(item => item.Name).ToArray();
            }
        }
    }

    public bool IsAcquired
    {
        get
        {
            lock (_sync)
            {
                return _held.Count > 0;
            }
        }
    }

    public bool IsOtherInstanceRunning() => PythonInstanceInterop.ProbeAny(_names.ProbeMutexNames);

    public int SignalFrontEvents() => PythonInstanceInterop.SignalEvents(_names.FrontEventNames);

    /// <summary>探测并在占用时通知 Python 前端；未占用则持有兼容 Mutex。失败（已占用）返回 false。</summary>
    public bool TryAcquire()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_held.Count > 0)
            {
                return true;
            }

            if (IsOtherInstanceRunning())
            {
                SignalFrontEvents();
                return false;
            }

            var acquired = new List<(string Name, IntPtr Handle)>();
            var occupied = false;
            foreach (var name in _names.HoldMutexNames.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var handle = PythonInstanceInterop.TryCreateMutex(name, out var alreadyExists);
                if (handle == IntPtr.Zero)
                {
                    // API 失败（如普通用户无 Global 权限/系统异常）：忽略该名称，避免把用户锁在门外。
                    continue;
                }

                if (alreadyExists)
                {
                    PythonInstanceInterop.CloseHandle(handle);
                    occupied = true;
                    break;
                }

                acquired.Add((name, handle));
            }

            if (occupied)
            {
                foreach (var item in acquired)
                {
                    PythonInstanceInterop.CloseHandle(item.Handle);
                }

                SignalFrontEvents();
                return false;
            }

            _held.AddRange(acquired);
            return true;
        }
    }

    /// <summary>直接关闭全部持有的句柄（不 ReleaseMutex；跨线程/重复调用安全）。</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var item in _held)
            {
                PythonInstanceInterop.CloseHandle(item.Handle);
            }

            _held.Clear();
        }
    }
}

/// <summary>
/// W4a 桌面日志文件（按天分文件、单文件 5MB 滚动、默认保留 30 天、追加前脱敏 token/URL 秘密）：
///   · `<dataDir>/logs/desktop-yyyy-MM-dd.log`，超过 5MB 滚到 `.1.log`/`.2.log`…（最多 9 个分卷）；
///   · 追加失败绝不抛（日志不影响主流程）；
///   · ScrubSecrets 清除 token= 查询参数、X-Printer-Token 头、cloud_token/cloud_device_token JSON 值与 URL userinfo 密码。
///   · 启动/退出清理超过 retentionDays 的日志文件；同时按 retention.json（缺省 24h、封顶 168h）
///     调用 LocalThumbStore.PruneExpired 清理过期本地单缩略图目录（对齐 Python 启动清理 order_thumbs.prune_expired）。
/// </summary>
public static class DesktopLog
{
    public const int DefaultRetentionDays = 30;
    public const int DefaultThumbRetentionHours = 24;
    public const int MaxThumbRetentionHours = 168;
    public const string RetentionFileName = "retention.json";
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

        // 同一启动/清理入口顺带清理本地单缩略图（按 retention.json 的保留小时；缺省 24h，封顶 168h）。
        try
        {
            LocalThumbStore.PruneExpired(dataDirectory, ReadThumbRetentionHours(dataDirectory), now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        // 同一启动清理入口顺带清理 N-up 拼版缓存（7 天 / 512 MiB；活跃引用与损坏 JSON 保守保留）。
        try
        {
            NupCacheCleaner.Prune(dataDirectory, now);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }

        return removed;
    }

    public static string RetentionPath(string dataDirectory) =>
        Path.Combine(Path.GetFullPath(dataDirectory), RetentionFileName);

    public static int ClampThumbRetentionHours(int hours) =>
        hours <= 0 ? DefaultThumbRetentionHours : Math.Min(hours, MaxThumbRetentionHours);

    /// <summary>读取本地单缩略图保留期（retention.json；缺失/损坏回落 24h，夹在 1..168h）。</summary>
    public static int ReadThumbRetentionHours(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return DefaultThumbRetentionHours;
        try
        {
            var path = RetentionPath(dataDirectory);
            if (!File.Exists(path)) return DefaultThumbRetentionHours;
            var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
            if (root?["retention_hours"] is JsonValue value)
            {
                if (value.TryGetValue<int>(out var hours)) return ClampThumbRetentionHours(hours);
                if (value.TryGetValue<double>(out var d) && double.IsFinite(d)) return ClampThumbRetentionHours((int)d);
                if (value.TryGetValue<string>(out var text) && int.TryParse(text, out var parsed)) return ClampThumbRetentionHours(parsed);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or NotSupportedException)
        {
        }
        return DefaultThumbRetentionHours;
    }

    /// <summary>持久化云端下发的保留期（小时，夹在 1..168h），下次启动清理沿用。</summary>
    public static void StoreThumbRetentionHours(string dataDirectory, int hours)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return;
        try
        {
            Directory.CreateDirectory(dataDirectory);
            var path = RetentionPath(dataDirectory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var payload = new JsonObject { ["retention_hours"] = ClampThumbRetentionHours(hours) };
            try
            {
                File.WriteAllText(temp, payload.ToJsonString(), new UTF8Encoding(false));
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }
}
