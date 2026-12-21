using Microsoft.Data.Sqlite;

namespace Hn.Backend.Runtime;

/// <summary>
/// 运维子命令：SQLite 在线备份与完整性检查（不启动 Kestrel、不触碰业务表写入）。
///   Hn.Backend --sqlite-backup &lt;source.db&gt; &lt;dest.db&gt;   （sqlite3_backup API：WAL 安全，源库在线可继续写）
///   Hn.Backend --sqlite-integrity &lt;db&gt;                 （PRAGMA integrity_check → 仅输出 ok/错误摘要，不带路径）
/// 恢复演练：停服务 → 将备份文件原子替换到目标路径（同时清 -wal/-shm）→ 启动 → /healthz。
/// </summary>
public static class SqliteBackupTool
{
    public static async Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        if (args.Length < 2) { Console.Error.WriteLine("usage: --sqlite-backup <source.db> <dest.db> | --sqlite-integrity <db>"); return 2; }
        try
        {
            if (args[0] == "--sqlite-integrity") return await IntegrityAsync(args[1], cancellationToken).ConfigureAwait(false);
            if (args[0] == "--sqlite-backup")
            {
                if (args.Length < 3) { Console.Error.WriteLine("usage: --sqlite-backup <source.db> <dest.db>"); return 2; }
                return await BackupAsync(args[1], args[2], cancellationToken).ConfigureAwait(false);
            }
            Console.Error.WriteLine("unknown command");
            return 2;
        }
        catch (Exception exception) when (exception is SqliteException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine("backup tool failed type=" + exception.GetType().Name + " code=" + (exception as SqliteException)?.SqliteErrorCode);
            return 1;
        }
    }

    private static string ConnectionString(string path, bool readOnly) =>
        new SqliteConnectionStringBuilder { DataSource = path, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString();

    private static async Task<int> BackupAsync(string source, string dest, CancellationToken ct)
    {
        var srcPath = Path.GetFullPath(source); var dstPath = Path.GetFullPath(dest);
        if (!File.Exists(srcPath)) { Console.Error.WriteLine("source database not found"); return 2; }
        if (string.Equals(srcPath, dstPath, StringComparison.OrdinalIgnoreCase)) { Console.Error.WriteLine("source and destination must differ"); return 2; }
        var dir = Path.GetDirectoryName(dstPath); if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        foreach (var stale in new[] { dstPath, dstPath + "-wal", dstPath + "-shm", dstPath + "-journal" })
            if (File.Exists(stale)) File.Delete(stale);
        await using (var src = new SqliteConnection(ConnectionString(srcPath, readOnly: true)))
        await using (var dst = new SqliteConnection(ConnectionString(dstPath, readOnly: false)))
        {
            await src.OpenAsync(ct).ConfigureAwait(false);
            await dst.OpenAsync(ct).ConfigureAwait(false);
            src.BackupDatabase(dst);
        }
        var bytes = new FileInfo(dstPath).Length;
        if (await IntegrityAsync(dstPath, ct).ConfigureAwait(false) != 0) { Console.Error.WriteLine("backup verification failed"); return 3; }
        Console.WriteLine($"BACKUP_OK bytes={bytes}");
        return 0;
    }

    private static async Task<int> IntegrityAsync(string db, CancellationToken ct)
    {
        var path = Path.GetFullPath(db);
        if (!File.Exists(path)) { Console.Error.WriteLine("database not found"); return 2; }
        await using var conn = new SqliteConnection(ConnectionString(path, readOnly: true));
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check";
        var rows = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) rows.Add(reader.GetString(0));
        if (rows.Count == 1 && rows[0] == "ok") { Console.WriteLine("INTEGRITY=ok"); return 0; }
        Console.WriteLine("INTEGRITY=failed count=" + rows.Count);
        return 4;
    }
}
