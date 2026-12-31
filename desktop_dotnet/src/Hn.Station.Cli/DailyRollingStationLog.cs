using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Hn.Station.Cli;

/// <summary>
/// 站点文件日志（对标 Python <c>_configure_logging</c> 的 StreamHandler + TimedRotatingFileHandler）：
/// <list type="bullet">
/// <item>写 <c>&lt;logsDir&gt;/station.log</c>（UTF-8 无 BOM、追加、线程安全）；</item>
/// <item>按天滚动：写入前若 station.log 的 LastWriteTime 本地日期早于今天且非空，
/// 归档为 <c>station.&lt;yyyy-MM-dd&gt;.log</c>（目标已存在则追加，绝不覆盖），只保留最近 7 个归档；</item>
/// <item>行格式 <c>yyyy-MM-dd HH:mm:ss.fff LEVEL message</c>（本地时间，LEVEL 大写）；</item>
/// <item>等级过滤 DEBUG &lt; INFO &lt; WARNING &lt; ERROR &lt; CRITICAL，未知等级回退 INFO；</item>
/// <item>同时镜像到 stderr；文件/IO 失败绝不阻断站点主流程，只提示一次。</item>
/// </list>
/// 构造函数不创建目录/文件（延迟到首次实际写入），<see cref="Dispose"/> 幂等。
/// </summary>
public sealed class DailyRollingStationLog : IStationLog, IDisposable
{
    private const int KeepArchives = 7;

    private static readonly string[] Levels = { "DEBUG", "INFO", "WARNING", "ERROR", "CRITICAL" };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    private static readonly Regex ArchiveNamePattern = new(
        @"^station\.\d{4}-\d{2}-\d{2}\.log$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly string _logsDir;
    private readonly string _logPath;
    private readonly int _threshold;
    private readonly TextWriter _stderr;
    private FileStream? _stream;
    private bool _disposed;
    private bool _ioFailureNotified;

    public DailyRollingStationLog(string logsDir, string level = "INFO", TextWriter? stderr = null)
    {
        if (string.IsNullOrWhiteSpace(logsDir))
        {
            throw new ArgumentException("logsDir 不能为空", nameof(logsDir));
        }

        _logsDir = logsDir;
        _logPath = Path.Combine(logsDir, "station.log");
        _threshold = ResolveLevelIndex(level);
        _stderr = stderr ?? Console.Error;
    }

    public void Debug(string message) => Write("DEBUG", message);

    public void Info(string message) => Write("INFO", message);

    public void Warning(string message) => Write("WARNING", message);

    public void Error(string message) => Write("ERROR", message);

    private static int ResolveLevelIndex(string? level)
    {
        var normalized = (level ?? string.Empty).Trim().ToUpperInvariant();
        var index = Array.IndexOf(Levels, normalized);
        return index >= 0 ? index : Array.IndexOf(Levels, "INFO");
    }

    private void Write(string level, string? message)
    {
        var levelIndex = Array.IndexOf(Levels, level);
        if (levelIndex < 0 || levelIndex < _threshold)
        {
            return;
        }

        var now = DateTime.Now;
        var line = now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                   + " " + level + " " + (message ?? string.Empty);

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            MirrorToStderrLocked(line);
            WriteToFileLocked(line, now);
        }
    }

    private void MirrorToStderrLocked(string line)
    {
        try
        {
            _stderr.WriteLine(line);
            _stderr.Flush();
        }
        catch
        {
            // stderr 不可写不影响文件日志/主流程
        }
    }

    private void WriteToFileLocked(string line, DateTime now)
    {
        try
        {
            Directory.CreateDirectory(_logsDir);
            RollIfNeededLocked(now);
            PruneArchivesLocked();

            _stream ??= new FileStream(
                _logPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);

            // 日志文件被外部清空/移动后继续写旧句柄会落空：以文件实际存在性兜底重开
            if (!File.Exists(_logPath))
            {
                try
                {
                    _stream.Dispose();
                }
                catch
                {
                    // 忽略
                }
                _stream = null;
                _stream = new FileStream(
                    _logPath,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete);
            }

            var bytes = Utf8NoBom.GetBytes(line + "\n");
            _stream.Write(bytes, 0, bytes.Length);
            _stream.Flush();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException or System.Security.SecurityException)
        {
            try
            {
                _stream?.Dispose();
            }
            catch
            {
                // 忽略关闭异常
            }
            _stream = null;
            NotifyIoFailureLocked(ex);
        }
    }

    /// <summary>若 station.log 是非空的旧日期文件，则归档为 station.&lt;该文件日期&gt;.log。</summary>
    private void RollIfNeededLocked(DateTime now)
    {
        if (!File.Exists(_logPath))
        {
            return;
        }

        DateTime lastWriteTime;
        long length;
        try
        {
            var info = new FileInfo(_logPath);
            lastWriteTime = info.LastWriteTime;
            length = info.Length;
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        if (length <= 0 || lastWriteTime.Date >= now.Date)
        {
            return;
        }

        try
        {
            _stream?.Dispose();
        }
        catch
        {
            // 忽略
        }
        _stream = null;

        var archivePath = Path.Combine(
            _logsDir,
            "station." + lastWriteTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");

        if (!File.Exists(archivePath))
        {
            try
            {
                File.Move(_logPath, archivePath);
                return;
            }
            catch (IOException)
            {
                // 目标在竞态下已存在：退化为追加内容到归档后删除当前文件
            }
        }

        var oldBytes = File.ReadAllBytes(_logPath);
        using (var archive = new FileStream(archivePath, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            archive.Write(oldBytes, 0, oldBytes.Length);
            archive.Flush();
        }
        File.Delete(_logPath);
    }

    private void PruneArchivesLocked()
    {
        try
        {
            if (!Directory.Exists(_logsDir))
            {
                return;
            }

            var archives = Directory.GetFiles(_logsDir, "station.????-??-??.log")
                .Select(path => (Path: path, Name: Path.GetFileName(path)))
                .Where(item => ArchiveNamePattern.IsMatch(item.Name))
                .OrderBy(item => item.Name, StringComparer.Ordinal)
                .ToList();

            while (archives.Count > KeepArchives)
            {
                var oldest = archives[0];
                archives.RemoveAt(0);
                try
                {
                    File.Delete(oldest.Path);
                }
                catch (IOException)
                {
                    // 单个归档删不掉不影响其余
                }
                catch (UnauthorizedAccessException)
                {
                    // 同上
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清理失败不影响写入
        }
    }

    private void NotifyIoFailureLocked(Exception ex)
    {
        if (_ioFailureNotified)
        {
            return;
        }
        _ioFailureNotified = true;
        try
        {
            _stderr.WriteLine($"站点文件日志不可用（仅 stderr）：{ex.Message}");
            _stderr.Flush();
        }
        catch
        {
            // 忽略
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            try
            {
                _stream?.Dispose();
            }
            catch
            {
                // 忽略关闭异常
            }
            _stream = null;
        }
    }
}
