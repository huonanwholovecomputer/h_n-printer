using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Data;

/// <summary>SQLite 连接工厂：每个连接统一 busy_timeout + foreign_keys；写连接初始化强制 WAL（并发读写不 BUSY）。</summary>
public sealed class SqliteConnectionFactory
{
    public string DatabasePath { get; }
    public int BusyTimeoutMs { get; }

    public SqliteConnectionFactory(string databasePath, int busyTimeoutMs = 5000)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("数据库路径不能为空", nameof(databasePath));
        if (busyTimeoutMs <= 0) throw new ArgumentOutOfRangeException(nameof(busyTimeoutMs));
        DatabasePath = Path.GetFullPath(databasePath);
        BusyTimeoutMs = busyTimeoutMs;
    }

    public string BuildConnectionString(bool readOnly = false, bool pooling = true)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = pooling,
            DefaultTimeout = Math.Max(1, (int)Math.Ceiling(BusyTimeoutMs / 1000.0)),
        };
        return builder.ToString();
    }

    public SqliteConnection Open(bool readOnly = false)
    {
        if (!readOnly)
        {
            var dir = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        }
        var connection = new SqliteConnection(BuildConnectionString(readOnly));
        connection.Open();
        try
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = $"PRAGMA busy_timeout={BusyTimeoutMs.ToString(CultureInfo.InvariantCulture)}; PRAGMA foreign_keys=ON;";
                command.ExecuteNonQuery();
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public async Task<SqliteConnection> OpenAsync(bool readOnly = false, CancellationToken cancellationToken = default)
    {
        if (!readOnly)
        {
            var dir = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        }
        var connection = new SqliteConnection(BuildConnectionString(readOnly));
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA busy_timeout={BusyTimeoutMs.ToString(CultureInfo.InvariantCulture)}; PRAGMA foreign_keys=ON;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

public sealed record SqliteRuntimeInfo(string JournalMode, int BusyTimeoutMs, bool ForeignKeys, int SchemaVersion, IReadOnlyList<string> Tables);

public static class SqliteDatabase
{
    public static async Task<SqliteRuntimeInfo> InitializeAsync(SqliteConnectionFactory factory, CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (var setup = connection.CreateCommand())
        {
            // journal_mode=WAL 不能写在事务里；busy_timeout 防双跑期 Python 侧持锁。
            setup.CommandText = $"PRAGMA busy_timeout={factory.BusyTimeoutMs.ToString(CultureInfo.InvariantCulture)}; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;";
            await setup.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await SqliteMigrator.ApplyAsync(factory, BackendMigrations.All, cancellationToken).ConfigureAwait(false);
        return await InspectAsync(factory, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<SqliteRuntimeInfo> InspectAsync(SqliteConnectionFactory factory, CancellationToken cancellationToken = default)
    {
        await using var connection = await factory.OpenAsync(readOnly: false, cancellationToken).ConfigureAwait(false);
        return await InspectConnectionAsync(connection, factory.BusyTimeoutMs, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<SqliteRuntimeInfo> InspectConnectionAsync(SqliteConnection connection, int busyTimeoutMs, CancellationToken cancellationToken = default)
    {
        async Task<string> Scalar(string sql)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToString(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) ?? "";
        }
        var journal = (await Scalar("PRAGMA journal_mode").ConfigureAwait(false)).ToLowerInvariant();
        var busy = int.TryParse(await Scalar("PRAGMA busy_timeout").ConfigureAwait(false), NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? b : 0;
        var fk = await Scalar("PRAGMA foreign_keys").ConfigureAwait(false) is "1" or "true" or "TRUE";
        var schemaVersion = 0;
        try { int.TryParse(await Scalar("SELECT COALESCE(MAX(version),0) FROM _hn_schema_migrations").ConfigureAwait(false), out schemaVersion); }
        catch (SqliteException) { schemaVersion = 0; }
        var tables = new List<string>();
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) tables.Add(reader.GetString(0));
        }
        return new SqliteRuntimeInfo(journal, busy, fk, schemaVersion, tables);
    }

    /// <summary>以只读连接读取真实库 schema（用于对照 Python 数据库，绝不写）；文件不存在直接抛错不创建。</summary>
    public static async Task<IReadOnlyList<string>> ReadTableNamesReadOnlyAsync(string databasePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(databasePath)) throw new FileNotFoundException("真实数据库不存在（只读检查不会创建）", databasePath);
        var builder = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(databasePath), Mode = SqliteOpenMode.ReadOnly, Pooling = false };
        await using var connection = new SqliteConnection(builder.ToString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var names = new List<string>();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) names.Add(reader.GetString(0));
        return names;
    }
}

public sealed record BackendMigration(int Version, string Name, string Sql);

public static class SqliteMigrator
{
    public static async Task<int> ApplyAsync(SqliteConnectionFactory factory, IEnumerable<BackendMigration> migrations, CancellationToken cancellationToken = default)
    {
        var ordered = migrations.OrderBy(m => m.Version).ToList();
        await using var connection = await factory.OpenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE IF NOT EXISTS _hn_schema_migrations (version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at TEXT NOT NULL);";
            await create.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        var applied = 0;
        foreach (var migration in ordered)
        {
            await using var tx = connection.BeginTransaction(deferred: false);
            try
            {
                await using (var check = connection.CreateCommand())
                {
                    check.Transaction = tx;
                    check.CommandText = "SELECT 1 FROM _hn_schema_migrations WHERE version=$v";
                    check.Parameters.AddWithValue("$v", migration.Version);
                    if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
                    {
                        await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }
                await using (var run = connection.CreateCommand())
                {
                    run.Transaction = tx;
                    run.CommandText = migration.Sql;
                    await run.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await using (var mark = connection.CreateCommand())
                {
                    mark.Transaction = tx;
                    mark.CommandText = "INSERT INTO _hn_schema_migrations(version,name,applied_at) VALUES($v,$n,$a)";
                    mark.Parameters.AddWithValue("$v", migration.Version);
                    mark.Parameters.AddWithValue("$n", migration.Name);
                    mark.Parameters.AddWithValue("$a", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    await mark.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
                await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                applied++;
            }
            catch
            {
                try { await tx.RollbackAsync(cancellationToken).ConfigureAwait(false); } catch (SqliteException) { }
                throw;
            }
        }
        return applied;
    }
}
