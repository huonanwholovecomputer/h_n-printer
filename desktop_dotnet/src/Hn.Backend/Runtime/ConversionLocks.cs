using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace Hn.Backend.Runtime;

public interface IConversionLease : IAsyncDisposable
{
    string LockKey { get; }
    string OwnerToken { get; }
    bool IsHeld { get; }
}

/// <summary>
/// 跨进程转换互斥：以独占文件句柄（FileShare.None）锁住 per-key 文件；Windows 用共享模式拒绝，
/// Linux/macOS .NET 以 flock 语义实现，无需原生 P/Invoke。预留用于 soffice/Markdown 预览转换，
/// 防止多个并发转换同时吃内存（配合 2GB 内存预算与默认 1 个转换槽）。
/// </summary>
public sealed class CrossProcessConversionLock
{
    private readonly string _directory;

    public CrossProcessConversionLock(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) throw new ArgumentException("锁目录不能为空", nameof(directory));
        _directory = Path.GetFullPath(directory);
    }

    public string LockFilePath(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("转换锁 key 不能为空", nameof(key));
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.Trim().ToLowerInvariant()))).ToLowerInvariant();
        return Path.Combine(_directory, $"soffice-{hash}.lock");
    }

    public static string SofficeKey(string jobKey) => "soffice:" + (jobKey ?? "").Trim().ToLowerInvariant();

    /// <summary>在 wait 内尝试取得独占锁；超时返回 null（不抛异常、不伪造已取得）。</summary>
    public async Task<IConversionLease?> TryAcquireAsync(string key, TimeSpan wait, CancellationToken cancellationToken = default)
    {
        var path = LockFilePath(key);
        Directory.CreateDirectory(_directory);
        var owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";
        var deadline = Stopwatch.StartNew();
        var maxWait = wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileStream? stream = null;
            try
            {
                stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 64, FileOptions.None);
                var payload = Encoding.UTF8.GetBytes(owner + Environment.NewLine);
                stream.SetLength(0);
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                return new FileLease(key, owner, path, stream);
            }
            catch (IOException)
            {
                if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
                if (deadline.Elapsed >= maxWait) return null;
                var remain = maxWait - deadline.Elapsed;
                var delay = remain < TimeSpan.FromMilliseconds(25) ? remain : TimeSpan.FromMilliseconds(25);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    private sealed class FileLease : IConversionLease
    {
        private FileStream? _stream;
        private readonly string _path;
        public string LockKey { get; }
        public string OwnerToken { get; }
        public bool IsHeld => _stream is not null;

        public FileLease(string key, string owner, string path, FileStream stream)
        {
            LockKey = key;
            OwnerToken = owner;
            _path = path;
            _stream = stream;
        }

        public async ValueTask DisposeAsync()
        {
            var stream = Interlocked.Exchange(ref _stream, null);
            if (stream is null) return;
            await stream.DisposeAsync().ConfigureAwait(false);
            try { File.Delete(_path); } catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }
}

/// <summary>2 GB 内存运维预算：限制同时在飞的转换数与预留字节，超限立即拒绝而不是把进程压到 OOM。</summary>
public sealed class MemoryBudgetGate
{
    private readonly object _gate = new();
    private readonly long _maxBytes;
    private readonly int _maxConcurrent;
    private long _reservedBytes;
    private int _active;

    public MemoryBudgetGate(long maxBytes = BackendOptions.DefaultMemoryLimitBytes, int maxConcurrent = 1)
    {
        if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (maxConcurrent <= 0) throw new ArgumentOutOfRangeException(nameof(maxConcurrent));
        _maxBytes = maxBytes;
        _maxConcurrent = maxConcurrent;
    }

    public long MaxBytes => _maxBytes;
    public int MaxConcurrent => _maxConcurrent;
    public long ReservedBytes { get { lock (_gate) return _reservedBytes; } }
    public int Active { get { lock (_gate) return _active; } }

    /// <summary>申请转换槽与估算字节；拒绝返回 null（调用方不得继续启动 soffice）。</summary>
    public MemoryBudgetLease? TryAcquire(long estimatedBytes = 0)
    {
        if (estimatedBytes < 0) throw new ArgumentOutOfRangeException(nameof(estimatedBytes));
        lock (_gate)
        {
            if (_active >= _maxConcurrent) return null;
            if (estimatedBytes > _maxBytes - _reservedBytes) return null;
            _active++;
            _reservedBytes += estimatedBytes;
            return new MemoryBudgetLease(this, estimatedBytes);
        }
    }

    private void Release(long estimatedBytes)
    {
        lock (_gate)
        {
            _active = Math.Max(0, _active - 1);
            _reservedBytes = Math.Max(0, _reservedBytes - estimatedBytes);
        }
    }

    public sealed class MemoryBudgetLease : IDisposable
    {
        private readonly MemoryBudgetGate _owner;
        private readonly long _bytes;
        private int _disposed;
        internal MemoryBudgetLease(MemoryBudgetGate owner, long bytes) { _owner = owner; _bytes = bytes; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.Release(_bytes);
        }
    }
}

public static class ConversionLockHolder
{
    /// <summary>诊断子进程：持锁并输出 READY，等待毫秒数后释放；用于跨进程锁验收，不启动任何转换器。</summary>
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length < 5 || args[0] != "--conversion-lock-holder")
        {
            Console.Error.WriteLine("usage: --conversion-lock-holder <lock-dir> <key> <wait-ms> <hold-ms>");
            return 2;
        }
        if (!int.TryParse(args[3], out var waitMs) || !int.TryParse(args[4], out var holdMs) || waitMs < 0 || holdMs < 0) return 2;
        var gate = new CrossProcessConversionLock(args[1]);
        await using var lease = await gate.TryAcquireAsync(args[2], TimeSpan.FromMilliseconds(waitMs), cancellationToken).ConfigureAwait(false);
        if (lease is null)
        {
            Console.WriteLine("TIMEOUT");
            return 3;
        }
        Console.WriteLine("READY");
        Console.Out.Flush();
        try { await Task.Delay(holdMs, cancellationToken).ConfigureAwait(false); }
        finally { await lease.DisposeAsync().ConfigureAwait(false); }
        return 0;
    }
}
