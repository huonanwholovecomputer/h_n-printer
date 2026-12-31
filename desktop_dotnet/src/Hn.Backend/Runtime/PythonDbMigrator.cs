using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Orders;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Runtime;

/// <summary>
/// P4-G 多源旧库迁移：ReadOnly 打开 Python 各库/JSON，写临时 C# v6 SQLite，
/// 事务导入 + 逐表行数/PRAGMA integrity_check 校验后原子替换目标；失败保留原目标。
/// 源文件只读且绝不改写；未知旧列/缺失可选源只在 warnings 汇报。
/// 用法：Hn.Backend --migrate-python-db &lt;python-backend-dir|orders.db&gt; &lt;dest.db&gt;
///       [--orders path] [--users path] [--fonts path] [--devices path]
///       [--secrets path] [--security path] [--retention path] [--claim path]
/// </summary>
public static class PythonDbMigrator
{
    private static readonly JsonSerializerOptions JsonOut = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed class Options
    {
        public string SourceArg = "", Destination = "";
        public string OrdersPath = "", UsersPath = "", FontsPath = "", DevicesPath = "", SecretsPath = "", SecurityPath = "", RetentionPath = "", ClaimPath = "";
        public string Root = "";
        public List<string> Warnings = new();
    }

    private sealed class Row : Dictionary<string, object?>
    {
        public Row() : base(StringComparer.OrdinalIgnoreCase) { }
    }

    private sealed class DestWriter
    {
        private readonly SqliteConnection _conn;
        private readonly SqliteTransaction _tx;
        private readonly Dictionary<string, SqliteCommand> _commands = new(StringComparer.Ordinal);
        public readonly Dictionary<string, long> Expected = new(StringComparer.Ordinal);
        public readonly List<string> Warnings;

        public DestWriter(SqliteConnection conn, SqliteTransaction tx, List<string> warnings)
        { _conn = conn; _tx = tx; Warnings = warnings; }

        public async Task PutAsync(string table, string[] cols, object?[] vals, bool orReplace = false)
        {
            var key = table + (orReplace ? "|replace" : "|insert");
            if (!_commands.TryGetValue(key, out var cmd))
            {
                cmd = _conn.CreateCommand();
                cmd.Transaction = _tx;
                var colList = string.Join(",", cols.Select(c => "\"" + c + "\""));
                var pars = string.Join(",", Enumerable.Range(0, cols.Length).Select(i => "$p" + i));
                cmd.CommandText = $"INSERT {(orReplace ? "OR REPLACE " : "")}INTO \"{table}\" ({colList}) VALUES ({pars})";
                for (var i = 0; i < cols.Length; i++) cmd.Parameters.Add(new SqliteParameter("$p" + i, DBNull.Value));
                _commands[key] = cmd;
            }
            try
            {
                for (var i = 0; i < vals.Length; i++) cmd.Parameters[i].Value = vals[i] ?? DBNull.Value;
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch (SqliteException ex)
            {
                throw new InvalidDataException($"写入目标表 {table} 失败: {ex.Message}", ex);
            }
            if (!orReplace) Expected[table] = Expected.GetValueOrDefault(table) + 1;
        }
    }

    private sealed class SourceDb : IAsyncDisposable
    {
        private readonly SqliteConnection _conn;
        public string Label { get; }
        public List<string> Warnings { get; }
        private SourceDb(SqliteConnection conn, string label, List<string> warnings)
        { _conn = conn; Label = label; Warnings = warnings; }

        public static async Task<SourceDb> OpenAsync(string path, string label, List<string> warnings)
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = Path.GetFullPath(path), Mode = SqliteOpenMode.ReadOnly, Pooling = false,
                DefaultTimeout = 5,
            };
            var conn = new SqliteConnection(csb.ToString());
            try
            {
                await conn.OpenAsync().ConfigureAwait(false);
                await using var pragma = conn.CreateCommand();
                pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA query_only=ON;";
                await pragma.ExecuteNonQueryAsync().ConfigureAwait(false);
                return new SourceDb(conn, label, warnings);
            }
            catch
            {
                await conn.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public async Task<bool> TableExistsAsync(string table)
        {
            await using var cmd = _conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$n LIMIT 1";
            cmd.Parameters.AddWithValue("$n", table);
            return await cmd.ExecuteScalarAsync().ConfigureAwait(false) is not null;
        }

        public async Task<long> CopyTableAsync(string table, string destTable, string[] destCols, Func<Row, (string[] Cols, object?[] Vals, bool Replace)> map, bool required = false)
        {
            if (!await TableExistsAsync(table).ConfigureAwait(false))
            {
                if (required) throw new InvalidDataException($"{Label} 缺少必需表 {table}");
                Warnings.Add($"{Label}: 缺少旧表 {table}，跳过");
                return 0;
            }
            var sourceCols = new List<string>();
            await using (var info = _conn.CreateCommand())
            {
                info.CommandText = $"PRAGMA table_info(\"{table}\")";
                await using var ir = await info.ExecuteReaderAsync().ConfigureAwait(false);
                while (await ir.ReadAsync().ConfigureAwait(false)) sourceCols.Add(ir.GetString(1));
            }
            if (sourceCols.Count == 0)
            {
                Warnings.Add($"{Label}: 旧表 {table} 无列，跳过");
                return 0;
            }
            return await ReadRowsAsync(table, async row =>
            {
                var mapped = map(row);
                if (mapped.Vals.Length == 0) return;
                await _writer!.PutAsync(destTable, mapped.Cols, mapped.Vals, mapped.Replace).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        // set by ImportDbAsync before CopyTable calls; keeps CopyTable signature compact.
        public DestWriter? _writer;

        public async Task<long> ReadRowsAsync(string table, Func<Row, Task> onRow)
        {
            var count = 0L;
            await using var q = _conn.CreateCommand();
            q.CommandText = $"SELECT * FROM \"{table}\"";
            await using var r = await q.ExecuteReaderAsync().ConfigureAwait(false);
            var names = new string[r.FieldCount];
            for (var i = 0; i < names.Length; i++) names[i] = r.GetName(i);
            while (await r.ReadAsync().ConfigureAwait(false))
            {
                var row = new Row();
                for (var i = 0; i < names.Length; i++) row[names[i]] = r.IsDBNull(i) ? null : r.GetValue(i);
                await onRow(row).ConfigureAwait(false);
                count++;
            }
            return count;
        }

        public ValueTask DisposeAsync() => _conn.DisposeAsync();
    }

    public static async Task<int> RunAsync(string[] args, TextWriter? stdout = null, TextWriter? stderr = null)
    {
        stdout ??= Console.Out;
        stderr ??= Console.Error;
        if (args.Length < 3 || args[0] != "--migrate-python-db")
        {
            await stderr.WriteLineAsync("用法: --migrate-python-db <python-backend-dir|orders.db> <dest.db> [--orders|--users|--fonts|--devices|--secrets|--security|--retention|--claim <path>]").ConfigureAwait(false);
            return 2;
        }
        try
        {
            var options = ParseOptions(args);
            var summary = await MigrateAsync(options, stderr).ConfigureAwait(false);
            await stdout.WriteLineAsync(JsonSerializer.Serialize(summary, JsonOut)).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or SqliteException or ArgumentException)
        {
            await stderr.WriteLineAsync("[migrate-python-db] 失败: " + ex.Message).ConfigureAwait(false);
            return 1;
        }
    }

    private static Options ParseOptions(string[] args)
    {
        var o = new Options { SourceArg = args[1], Destination = args[2] };
        for (var i = 3; i < args.Length; i++)
        {
            var flag = args[i];
            if (i + 1 >= args.Length) throw new ArgumentException($"参数 {flag} 缺少路径");
            var val = args[++i];
            switch (flag)
            {
                case "--orders": o.OrdersPath = val; break;
                case "--users": o.UsersPath = val; break;
                case "--fonts": o.FontsPath = val; break;
                case "--devices": o.DevicesPath = val; break;
                case "--secrets": o.SecretsPath = val; break;
                case "--security": o.SecurityPath = val; break;
                case "--retention": o.RetentionPath = val; break;
                case "--claim": o.ClaimPath = val; break;
                default: throw new ArgumentException($"未知参数 {flag}");
            }
        }
        return o;
    }

    private static string? Existing(string? explicitPath, string candidate, Options o, string label, bool explicitProvided)
    {
        if (explicitProvided)
        {
            if (!File.Exists(explicitPath)) throw new InvalidDataException($"指定的 {label} 不存在: {explicitPath}");
            return Path.GetFullPath(explicitPath!);
        }
        return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
    }

    private static async Task<Dictionary<string, object>> MigrateAsync(Options o, TextWriter stderr)
    {
        var sourceArg = Path.GetFullPath(o.SourceArg);
        var isDir = Directory.Exists(sourceArg);
        if (!isDir && !File.Exists(sourceArg)) throw new InvalidDataException($"源路径不存在: {sourceArg}");
        var root = isDir ? sourceArg : (Path.GetDirectoryName(sourceArg) ?? Environment.CurrentDirectory);
        o.Root = root;
        var orders = string.IsNullOrEmpty(o.OrdersPath)
            ? (isDir ? Path.Combine(root, "orders.db") : sourceArg)
            : Existing(o.OrdersPath, o.OrdersPath, o, "orders.db", true)!;
        if (!File.Exists(orders)) throw new InvalidDataException($"找不到 orders.db: {orders}");
        orders = Path.GetFullPath(orders);
        var users = Existing(o.UsersPath, Path.Combine(root, "users.db"), o, "users.db", !string.IsNullOrEmpty(o.UsersPath));
        var fontsCandidate = File.Exists(Path.Combine(root, "fonts", "fonts.db")) ? Path.Combine(root, "fonts", "fonts.db") : Path.Combine(root, "fonts.db");
        var fonts = Existing(o.FontsPath, fontsCandidate, o, "fonts.db", !string.IsNullOrEmpty(o.FontsPath));
        var devices = Existing(o.DevicesPath, Path.Combine(root, "devices.json"), o, "devices.json", !string.IsNullOrEmpty(o.DevicesPath));
        var secrets = Existing(o.SecretsPath, Path.Combine(root, "device_secrets.json"), o, "device_secrets.json", !string.IsNullOrEmpty(o.SecretsPath));
        var securityCandidate = File.Exists(Path.Combine(root, "uploads", "security_config.json"))
            ? Path.Combine(root, "uploads", "security_config.json") : Path.Combine(root, "security_config.json");
        var security = Existing(o.SecurityPath, securityCandidate, o, "security_config.json", !string.IsNullOrEmpty(o.SecurityPath));
        var retentionCandidate = File.Exists(Path.Combine(root, "uploads", "retention_config.json"))
            ? Path.Combine(root, "uploads", "retention_config.json") : Path.Combine(root, "retention_config.json");
        var retention = Existing(o.RetentionPath, retentionCandidate, o, "retention_config.json", !string.IsNullOrEmpty(o.RetentionPath));
        var claim = Existing(o.ClaimPath, Path.Combine(root, "printer_claim.json"), o, "printer_claim.json", !string.IsNullOrEmpty(o.ClaimPath));

        var dst = Path.GetFullPath(o.Destination);
        if (dst.EndsWith(Path.DirectorySeparatorChar) || Directory.Exists(dst)) throw new ArgumentException($"目标路径是目录: {dst}");
        foreach (var src in new[] { orders, users, fonts, devices, secrets, security, retention, claim })
            if (src is not null && string.Equals(Path.GetFullPath(src), dst, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("目标数据库不能覆盖任何源文件");
        var dstDir = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(dstDir)) Directory.CreateDirectory(dstDir);
        else dstDir = Environment.CurrentDirectory;

        var temp = Path.Combine(dstDir, "." + Path.GetFileName(dst) + ".migrating-" + Guid.NewGuid().ToString("N") + ".tmp");
        var warnings = o.Warnings;
        try
        {
            await SqliteDatabase.InitializeAsync(new SqliteConnectionFactory(temp, 5000)).ConfigureAwait(false);
            SqliteConnection.ClearAllPools();
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = temp, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false, DefaultTimeout = 5,
            };
            await using var dest = new SqliteConnection(csb.ToString());
            await dest.OpenAsync().ConfigureAwait(false);
            await ExecAsync(dest, null, "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=OFF; PRAGMA synchronous=NORMAL;").ConfigureAwait(false);
            await using var tx = dest.BeginTransaction(deferred: false);
            var writer = new DestWriter(dest, tx, warnings);

            await ImportOrdersDbAsync(orders, writer, warnings).ConfigureAwait(false);
            if (users is not null) await ImportUsersDbAsync(users, writer, warnings).ConfigureAwait(false);
            else warnings.Add("users.db 不存在，跳过 users/license_keys/download_*");
            if (fonts is not null) await ImportFontsDbAsync(fonts, writer, warnings).ConfigureAwait(false);
            else warnings.Add("fonts.db 不存在，跳过云端字体库");
            await ImportJsonSourcesAsync(devices, secrets, claim, security, retention, writer, warnings).ConfigureAwait(false);

            await tx.CommitAsync().ConfigureAwait(false);
            // 逐表行数校验（app_flags 使用 OR REPLACE，按唯一键计数单列 expected 不适用，跳过严格等值）。
            foreach (var kv in writer.Expected)
            {
                var actual = await CountAsync(dest, kv.Key).ConfigureAwait(false);
                if (actual != kv.Value) throw new InvalidDataException($"迁移后行数不一致：{kv.Key} 期望 {kv.Value} 实际 {actual}");
            }
            var integrity = await ScalarAsync(dest, "PRAGMA integrity_check").ConfigureAwait(false);
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("PRAGMA integrity_check 未通过: " + integrity);
            var fk = await ForeignKeySummaryAsync(dest).ConfigureAwait(false);
            if (fk.Count > 0)
                warnings.Add($"legacy foreign_key_check 非空（保留历史悬空引用）: 共 {fk.Count} 行，首条 {fk.First}");
            var schemaVersion = Convert.ToInt32(await ScalarAsync(dest, "SELECT COALESCE(MAX(version),0) FROM _hn_schema_migrations").ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (schemaVersion != BackendMigrations.All.Max(m => m.Version))
                throw new InvalidDataException($"目标 schema 版本异常: {schemaVersion}");

            await ExecAsync(dest, null, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;").ConfigureAwait(false);
            await dest.CloseAsync().ConfigureAwait(false);
            SqliteConnection.ClearAllPools();

            var tables = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var t in ManagedTables)
            {
                await using var check = new SqliteConnection(csb.ToString());
                await check.OpenAsync().ConfigureAwait(false);
                tables[t] = await CountAsync(check, t).ConfigureAwait(false);
            }

            ReplaceDestinationCleanupSidecars(temp, dst);
            return new Dictionary<string, object>
            {
                ["success"] = true,
                ["destination"] = dst,
                ["schema_version"] = schemaVersion,
                ["integrity_check"] = "ok",
                ["tables"] = tables,
                ["warnings"] = warnings,
            };
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            TryDelete(temp);
            TryDelete(temp + "-wal");
            TryDelete(temp + "-shm");
            TryDelete(temp + "-journal");
            throw;
        }
    }

    private static readonly string[] ManagedTables =
    {
        "files", "orders", "order_files", "print_runs", "finance_config", "users", "user_removal_records",
        "license_keys", "download_codes", "download_grants", "app_flags", "token_versions", "bind_keys",
        "fonts", "font_wants", "font_want_devices", "font_holds", "font_downloads",
        "devices", "device_tokens", "device_capabilities", "device_credentials",
        "stations", "station_batches", "station_events", "station_task_progress", "station_commands",
    };

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 覆盖已有目标库时先备份并移走旧主库及其 -wal/-shm/-journal 边车，再原子移入新库；
    /// 避免旧 WAL 回放到新库导致损坏；任何一步失败都恢复旧主库与边车，保留原目标。
    /// </summary>
    private static void ReplaceDestinationCleanupSidecars(string temp, string dst)
    {
        var sidecars = new[] { "-wal", "-shm", "-journal" };
        var token = Guid.NewGuid().ToString("N");
        var backupMain = dst + ".prevmove-" + token;
        var backups = new Dictionary<string, string>(StringComparer.Ordinal);
        var movedMain = false;
        try
        {
            if (File.Exists(dst)) { File.Move(dst, backupMain); movedMain = true; }
            foreach (var suffix in sidecars)
            {
                var srcSide = dst + suffix;
                if (!File.Exists(srcSide)) continue;
                var bak = dst + ".prevmove-" + token + suffix;
                File.Move(srcSide, bak);
                backups[srcSide] = bak;
            }
            File.Move(temp, dst, overwrite: false);
            // 新目标已落位后，不允许旧边车名字残留（正常已在备份里；再防御性清理）。
            foreach (var suffix in sidecars) TryDelete(dst + suffix);
            TryDelete(backupMain);
            foreach (var bak in backups.Values) TryDelete(bak);
        }
        catch
        {
            // 回滚到旧目标：先清掉可能已落位的新主库（仅当它来自本次 temp 已是新库且旧主库存在备份时），恢复旧主库/边车。
            try
            {
                if (movedMain && File.Exists(backupMain))
                {
                    if (File.Exists(dst)) TryDelete(dst);
                    foreach (var suffix in sidecars) TryDelete(dst + suffix);
                    File.Move(backupMain, dst);
                }
                foreach (var kv in backups)
                    if (File.Exists(kv.Value)) File.Move(kv.Value, kv.Key, overwrite: true);
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static async Task ExecAsync(SqliteConnection conn, SqliteTransaction? tx, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task<long> CountAsync(SqliteConnection conn, string table)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static async Task<string> ScalarAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        var lines = new List<string>();
        while (await r.ReadAsync().ConfigureAwait(false))
        {
            for (var i = 0; i < r.FieldCount; i++) if (!r.IsDBNull(i)) lines.Add(r.GetValue(i)?.ToString() ?? "");
            if (lines.Count > 0) break;
        }
        return string.Join("; ", lines);
    }

    private static async Task<(long Count, string First)> ForeignKeySummaryAsync(SqliteConnection conn)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA foreign_key_check";
        await using var reader = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        long count = 0;
        var first = "";
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            if (count == 0)
            {
                var cols = new List<string>();
                for (var i = 0; i < reader.FieldCount; i++)
                    cols.Add(reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "");
                first = string.Join("; ", cols);
            }
            count++;
        }
        return (count, first);
    }

    private static object? Raw(Row r, string name) => r.TryGetValue(name, out var v) && v is not null && v != DBNull.Value ? v : null;

    private static string TextVal(object? v) => v switch
    {
        null => "",
        string s => s,
        byte[] b => Encoding.UTF8.GetString(b),
        bool b => b ? "1" : "0",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    private static string Str(Row r, string name, string def = "") => Raw(r, name) is { } v ? TextVal(v) : def;

    private static string? StrOrNull(Row r, string name)
    {
        var v = Raw(r, name);
        if (v is null) return null;
        var s = TextVal(v);
        return s.Length == 0 ? null : s;
    }

    private static int ToInt(object? v, int def = 0)
    {
        if (v is null) return def;
        if (v is bool b) return b ? 1 : 0;
        if (v is long l) return l > int.MaxValue ? int.MaxValue : l < int.MinValue ? int.MinValue : (int)l;
        if (v is double d) return double.IsFinite(d) ? (int)Math.Clamp(d, int.MinValue, int.MaxValue) : def;
        if (v is string s)
        {
            s = s.Trim();
            if (s.Length == 0) return def;
            if (bool.TryParse(s, out var bb)) return bb ? 1 : 0;
            var low = s.ToLowerInvariant();
            if (low is "yes" or "on") return 1;
            if (low is "no" or "off") return 0;
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ll)) return ll > int.MaxValue ? int.MaxValue : ll < int.MinValue ? int.MinValue : (int)ll;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dd)) return (int)Math.Clamp(dd, int.MinValue, int.MaxValue);
        }
        return def;
    }

    private static long ToLong(object? v, long def = 0)
    {
        if (v is null) return def;
        if (v is long l) return l;
        if (v is double d) return double.IsFinite(d) ? (long)d : def;
        if (v is string s)
        {
            s = s.Trim();
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ll)) return ll;
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dd) && double.IsFinite(dd)) return (long)dd;
        }
        return def;
    }

    private static double ToDouble(object? v, double def = 0)
    {
        if (v is null) return def;
        if (v is double d) return double.IsFinite(d) ? d : def;
        if (v is long l) return l;
        if (v is string s && double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var dd) && double.IsFinite(dd)) return dd;
        return def;
    }

    private static int Int(Row r, string name, int def = 0) => ToInt(Raw(r, name), def);
    private static int BoolInt(Row r, string name, int def = 0) => ToInt(Raw(r, name), def);
    private static long Long(Row r, string name, long def = 0) => ToLong(Raw(r, name), def);
    private static double Dbl(Row r, string name, double def = 0) => ToDouble(Raw(r, name), def);

    private static object? NLong(Row r, string name)
    {
        var v = Raw(r, name);
        return v is null ? null : ToLong(v, 0);
    }

    private static object? NText(Row r, string name) => StrOrNull(r, name);

    private static string GuessMime(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "pdf" => "application/pdf",
            "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "doc" => "application/msword",
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            "xls" => "application/vnd.ms-excel",
            "pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            "ppt" => "application/vnd.ms-powerpoint",
            "wps" => "application/vnd.ms-works",
            "et" => "application/vnd.ms-excel",
            "rtf" => "application/rtf",
            "dps" => "application/vnd.ms-powerpoint",
            "odp" => "application/vnd.oasis.opendocument.presentation",
            "txt" => "text/plain; charset=utf-8",
            "md" => "text/markdown; charset=utf-8",
            "csv" => "text/csv; charset=utf-8",
            "jpg" or "jpeg" => "image/jpeg",
            "png" => "image/png",
            "webp" => "image/webp",
            "gif" => "image/gif",
            "bmp" => "image/bmp",
            "tif" or "tiff" => "image/tiff",
            _ => "",
        };
    }

    private static async Task ImportOrdersDbAsync(string path, DestWriter w, List<string> warnings)
    {
        await using var src = await SourceDb.OpenAsync(path, "orders.db", warnings).ConfigureAwait(false);
        src._writer = w;
        var ordersCols = new[]
        {
            "id", "file_id", "file", "copies", "status", "created_at", "openid", "duplex", "page_count", "price_per_page",
            "total_price", "is_free", "manual_status_by", "manual_status_at", "order_number", "remark", "delivery_enabled",
            "delivery_location", "delivery_percentage", "urgency", "urgency_price", "cover_page", "cover_page_price",
            "pickup_address", "auto_print", "schedule_mode", "scheduled_at", "schedule_frozen", "schedule_frozen_at",
            "manual_user_by", "manual_user_at", "source", "owner_name", "is_admin_print", "client_request_id",
            "print_started_at", "received_client", "target_client", "submitted_by_client", "duplex_stage", "duplex_note",
            "coverage_avg", "coverage_equiv", "coverage_pages", "coverage_source", "station_id",
        };
        await src.CopyTableAsync("files", "files", new[]
        {
            "id", "original_name", "saved_name", "path", "size", "created_at", "page_count", "openid", "md5",
            "page_count_verified", "publisher_client", "retention_hours", "deleted_at", "mime",
        }, row =>
        {
            var id = Str(row, "id");
            if (id.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            var mime = Raw(row, "mime") is not null ? Str(row, "mime") : GuessMime(Str(row, "saved_name", Str(row, "original_name")));
            return (new[]
            {
                "id", "original_name", "saved_name", "path", "size", "created_at", "page_count", "openid", "md5",
                "page_count_verified", "publisher_client", "retention_hours", "deleted_at", "mime",
            }, new object?[]
            {
                id, Str(row, "original_name"), Str(row, "saved_name"), Str(row, "path"), Long(row, "size"), Str(row, "created_at"),
                Int(row, "page_count", 0), Str(row, "openid"), Str(row, "md5"), BoolInt(row, "page_count_verified"),
                Str(row, "publisher_client"), Int(row, "retention_hours", 0), Str(row, "deleted_at"), mime,
            }, false);
        }, required: true).ConfigureAwait(false);

        await src.CopyTableAsync("orders", "orders", ordersCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            var rowOpenid = Str(row, "openid");
            var rowSource = Str(row, "source").Trim();
            if (rowSource.Length == 0) rowSource = string.Equals(rowOpenid.Trim(), "local", StringComparison.Ordinal) ? "local" : "wechat";
            return (ordersCols, new object?[]
            {
                Long(row, "id"), NText(row, "file_id"), Str(row, "file"), Int(row, "copies", 1), Str(row, "status", "printing"),
                Str(row, "created_at"), rowOpenid, Str(row, "duplex", "on"), Int(row, "page_count", 1),
                Dbl(row, "price_per_page", 0.25), Dbl(row, "total_price"), BoolInt(row, "is_free"), Str(row, "manual_status_by"),
                Str(row, "manual_status_at"), Str(row, "order_number"), Str(row, "remark"), BoolInt(row, "delivery_enabled"),
                Str(row, "delivery_location"), Dbl(row, "delivery_percentage"), Str(row, "urgency", "低"), Dbl(row, "urgency_price"),
                Int(row, "cover_page"), Dbl(row, "cover_page_price", 0.10), Str(row, "pickup_address"), BoolInt(row, "auto_print"),
                Str(row, "schedule_mode", "now"), Str(row, "scheduled_at"), BoolInt(row, "schedule_frozen"), Str(row, "schedule_frozen_at"),
                Str(row, "manual_user_by"), Str(row, "manual_user_at"), rowSource, Str(row, "owner_name"),
                BoolInt(row, "is_admin_print"), Str(row, "client_request_id"), Str(row, "print_started_at"),
                Str(row, "received_client"), Str(row, "target_client"), Str(row, "submitted_by_client"),
                Str(row, "duplex_stage"), Str(row, "duplex_note"), Dbl(row, "coverage_avg"), Dbl(row, "coverage_equiv"),
                Int(row, "coverage_pages"), Str(row, "coverage_source"), Str(row, "station_id"),
            }, false);
        }, required: true).ConfigureAwait(false);

        var ofCols = new[]
        {
            "id", "order_id", "file_id", "file_name", "copies", "page_count", "price_per_page", "total_price", "is_free",
            "status", "created_at", "page_range", "operator_client", "duplex", "sort_index", "bundle_id", "bundle_label",
            "md_engine", "stage", "batch_id", "pass1_done_at", "sheets_expected", "sheets_counted", "page_range_original",
            "page_range_truncated", "image_orientation", "simplex_pages", "blank_tail_exclude", "reject_reason", "locked_at",
            "last_operator_client", "needs_repricing", "page_count_verified",
            "color_mode", "pages_per_sheet", "collate", "ppt_options",
        };
        await src.CopyTableAsync("order_files", "order_files", ofCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            var pageRange = Str(row, "page_range");
            var colorMode = OrderMath.NormalizeColorMode(Str(row, "color_mode"));
            var pagesPerSheet = OrderMath.NormalizePagesPerSheet(Raw(row, "pages_per_sheet"));
            var collateRaw = Raw(row, "collate") ?? Raw(row, "is_collated");
            var collate = collateRaw is null ? 1 : (ToInt(collateRaw, 1) != 0 ? 1 : 0);
            var pptOptions = OrderMath.NormalizePptOptionsString(Str(row, "ppt_options", "{}"));
            return (ofCols, new object?[]
            {
                Long(row, "id"), Long(row, "order_id"), NText(row, "file_id"), Str(row, "file_name"), Int(row, "copies", 1),
                Int(row, "page_count", 1), Dbl(row, "price_per_page", 0.25), Dbl(row, "total_price"), BoolInt(row, "is_free"),
                Str(row, "status", "printing"), Str(row, "created_at"), pageRange, Str(row, "operator_client"), Str(row, "duplex", "on"),
                Int(row, "sort_index"), Str(row, "bundle_id"), Str(row, "bundle_label"), Str(row, "md_engine"), Str(row, "stage"),
                Str(row, "batch_id"), Str(row, "pass1_done_at"), Int(row, "sheets_expected"), Int(row, "sheets_counted"),
                Raw(row, "page_range_original") is not null ? Str(row, "page_range_original") : pageRange,
                BoolInt(row, "page_range_truncated"), Str(row, "image_orientation", "auto"), Str(row, "simplex_pages"),
                BoolInt(row, "blank_tail_exclude"), Str(row, "reject_reason"), Str(row, "locked_at"),
                Str(row, "last_operator_client"), BoolInt(row, "needs_repricing"), BoolInt(row, "page_count_verified", 1),
                colorMode, pagesPerSheet, collate, pptOptions,
            }, false);
        }, required: true).ConfigureAwait(false);

        var prCols = new[]
        {
            "id", "order_id", "order_file_id", "file_key", "client_run_id", "printed_at", "pages", "blanks",
            "cov_milli", "avg_cov", "equiv5", "estimated_pages", "source", "measured_at",
        };
        await src.CopyTableAsync("print_runs", "print_runs", prCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (prCols, new object?[]
            {
                Long(row, "id"), Long(row, "order_id"), Long(row, "order_file_id"), Str(row, "file_key"), Str(row, "client_run_id"),
                Str(row, "printed_at"), Int(row, "pages"), Int(row, "blanks"), Str(row, "cov_milli"), Dbl(row, "avg_cov"),
                Dbl(row, "equiv5"), Int(row, "estimated_pages"), Str(row, "source", "gdi"), Str(row, "measured_at"),
            }, false);
        }).ConfigureAwait(false);

        var fcCols = new[] { "id", "data", "updated_at", "rev" };
        await src.CopyTableAsync("finance_config", "finance_config", fcCols, row =>
        {
            var id = Int(row, "id", 1);
            return (fcCols, new object?[] { id, Str(row, "data"), Str(row, "updated_at"), Int(row, "rev") }, false);
        }).ConfigureAwait(false);

        const string DefaultStationCaps = "{\"auto_start\":true,\"duplex\":\"none\",\"panel\":false}";
        await CopyStationsIfPresentAsync(src, "stations", new[]
        {
            "id", "name", "location", "duplex", "capabilities", "auto_start", "panel", "paused", "pause_mode", "pause_reason",
            "registered_at", "updated_at", "owner_name", "status", "schedule_json", "max_queue", "capabilities_json",
            "last_seen", "created_at",
        }, row => new object?[]
        {
            Str(row, "id"), Str(row, "name"), Str(row, "location"),
            StationDuplex(row), Str(row, "capabilities") is { Length: > 0 } oldCaps ? oldCaps : (Str(row, "capabilities_json") is { Length: > 0 } cj ? cj : "{}"),
            StationAutoStart(row, DefaultStationCaps), StationPanel(row, DefaultStationCaps), StationPaused(row),
            Str(row, "pause_mode"), Str(row, "pause_reason"),
            StationRegisteredAt(row), Str(row, "updated_at"),
            Str(row, "owner_name"), StationStatus(row), Str(row, "schedule_json") is { Length: > 0 } sj ? sj : "{}",
            Int(row, "max_queue", 20), StationCapsJson(row, DefaultStationCaps), Str(row, "last_seen"),
            StationCreatedAt(row),
        }).ConfigureAwait(false);
        await CopyStationsIfPresentAsync(src, "station_commands", new[]
        {
            "cmd_id", "station_id", "command", "task_id", "order_id", "batch_id", "payload_json", "source",
            "issued_by", "status", "ack_message", "ttl_seconds", "created_at", "expires_at", "acked_at",
        }, row => new object?[]
        {
            Str(row, "cmd_id"), Str(row, "station_id"), Str(row, "command"), Int(row, "task_id"), Int(row, "order_id"),
            Str(row, "batch_id"), Str(row, "payload_json", "{}") is { Length: > 0 } pj ? pj : "{}", Str(row, "source"),
            Str(row, "issued_by"), Str(row, "status", "pending"), Str(row, "ack_message"), Int(row, "ttl_seconds", 60),
            Str(row, "created_at"), Str(row, "expires_at"), Str(row, "acked_at"),
        }).ConfigureAwait(false);
        await CopyStationsIfPresentAsync(src, "station_batches", new[]
        {
            "batch_id", "station_id", "task_id", "order_id", "stage", "sheets_expected", "sheets_counted",
            "printed_at", "created_at", "updated_at",
        }, row => new object?[]
        {
            Str(row, "batch_id"), Str(row, "station_id"), Int(row, "task_id"), Int(row, "order_id"),
            Str(row, "stage", "planned"), Int(row, "sheets_expected"), Int(row, "sheets_counted"),
            Str(row, "printed_at"), Str(row, "created_at"), Str(row, "updated_at"),
        }).ConfigureAwait(false);
        await CopyStationsIfPresentAsync(src, "station_events", new[]
        {
            "id", "dedupe_key", "event_id", "station_id", "batch_id", "order_id", "task_id", "kind",
            "fingerprint", "outcome", "stage_before", "stage_after", "created_at",
            "received_at", "applied", "status", "response",
        }, row => new object?[]
        {
            NLong(row, "id"), Str(row, "dedupe_key"), Str(row, "event_id"), Str(row, "station_id"),
            Str(row, "batch_id"), Int(row, "order_id"), Int(row, "task_id"), Str(row, "kind"),
            Str(row, "fingerprint"), Str(row, "outcome", "applied"), Str(row, "stage_before"),
            Str(row, "stage_after"), Str(row, "created_at"),
            Str(row, "created_at"),
            string.Equals(Str(row, "outcome", "applied"), "applied", StringComparison.Ordinal) ? 1 : 0,
            Str(row, "stage_after") is { Length: > 0 } stageAfter ? stageAfter : Str(row, "outcome", "applied"),
            Str(row, "response", "{}") is { Length: > 0 } response ? response : "{}",
        }).ConfigureAwait(false);
        await CopyStationsIfPresentAsync(src, "station_task_progress", new[]
        {
            "station_id", "task_id", "stage", "status", "updated_at",
        }, row => new object?[]
        {
            Str(row, "station_id"), Long(row, "task_id"), Str(row, "stage"), Str(row, "status"), Str(row, "updated_at"),
        }).ConfigureAwait(false);
    }

    private static async Task CopyStationsIfPresentAsync(SourceDb src, string table, string[] cols, Func<Row, object?[]> map)
    {
        if (!await src.TableExistsAsync(table).ConfigureAwait(false)) return;
        await src.CopyTableAsync(table, table, cols, row => (cols, map(row), false)).ConfigureAwait(false);
    }

    private static JsonObject? StationCaps(Row row, string fallback)
    {
        var raw = Raw(row, "capabilities_json") ?? Raw(row, "capabilities");
        if (raw is null) return JsonNode.Parse(fallback) as JsonObject;
        try { return JsonNode.Parse(TextVal(raw)) as JsonObject; } catch (JsonException) { return null; }
    }

    private static string StationCapsJson(Row row, string fallback)
    {
        var text = Str(row, "capabilities_json");
        if (text.Length > 0) return text;
        var old = Str(row, "capabilities");
        return old.Length > 0 ? old : fallback;
    }

    private static string StationDuplex(Row row)
    {
        var caps = StationCaps(row, "{}");
        var fromCaps = caps is not null && caps["duplex"] is JsonValue dv && dv.TryGetValue<string>(out var ds) ? ds : "";
        if (fromCaps.Length > 0) return fromCaps;
        return Str(row, "duplex", "none");
    }

    private static int StationAutoStart(Row row, string fallback)
    {
        if (Raw(row, "auto_start") is not null) return BoolInt(row, "auto_start");
        var caps = StationCaps(row, fallback);
        return caps?["auto_start"] is JsonValue v && v.TryGetValue<bool>(out var b) && b ? 1 : 0;
    }

    private static int StationPanel(Row row, string fallback)
    {
        if (Raw(row, "panel") is not null) return BoolInt(row, "panel");
        var caps = StationCaps(row, fallback);
        return caps?["panel"] is JsonValue v && v.TryGetValue<bool>(out var b) && b ? 1 : 0;
    }

    private static int StationPaused(Row row)
    {
        if (Raw(row, "status") is not null)
            return string.Equals(Str(row, "status").Trim(), "paused", StringComparison.Ordinal) ? 1 : 0;
        return BoolInt(row, "paused");
    }

    private static string StationStatus(Row row)
    {
        var status = Str(row, "status").Trim();
        if (status.Length > 0) return status;
        return BoolInt(row, "paused") != 0 ? "paused" : "offline";
    }

    private static string StationCreatedAt(Row row)
    {
        var createdAt = Str(row, "created_at");
        return createdAt.Length > 0 ? createdAt : Str(row, "registered_at");
    }

    private static string StationRegisteredAt(Row row)
    {
        var registered = Str(row, "registered_at");
        return registered.Length > 0 ? registered : Str(row, "created_at");
    }

    private static async Task ImportUsersDbAsync(string path, DestWriter w, List<string> warnings)
    {
        await using var src = await SourceDb.OpenAsync(path, "users.db", warnings).ConfigureAwait(false);
        src._writer = w;
        var uCols = new[]
        {
            "openid", "nickname", "avatar_path", "updated_at", "role", "temp_until", "theme_mode", "bound_openid", "removed_at", "removed_by",
        };
        var removalCols = new[] { "openid", "removed_by", "removed_at", "previous_role", "reason" };
        await src.CopyTableAsync("users", "users", uCols, row =>
        {
            var openid = Str(row, "openid");
            if (openid.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            var removedAt = Str(row, "removed_at");
            return (uCols, new object?[]
            {
                openid, Str(row, "nickname"), Str(row, "avatar_path"), Str(row, "updated_at"), Str(row, "role", "guest"),
                StrOrNull(row, "temp_until"), Str(row, "theme_mode", "auto"), Str(row, "bound_openid"), removedAt, Str(row, "removed_by"),
            }, false);
        }, required: true).ConfigureAwait(false);
        // user_removal_records 从 users.removed_at/removed_by 派生（Python 无独立表）
        if (await src.TableExistsAsync("users").ConfigureAwait(false))
        {
            await src.ReadRowsAsync("users", async row =>
            {
                var openid = Str(row, "openid");
                var removedAt = Str(row, "removed_at");
                if (openid.Length == 0 || removedAt.Length == 0) return;
                await w.PutAsync("user_removal_records", removalCols, new object?[]
                {
                    openid, Str(row, "removed_by"), removedAt, Str(row, "role", "guest"), "migrated_from_python",
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }

        var lkCols = new[]
        {
            "id", "key", "created_by", "used_by", "validity_minutes", "created_at", "expires_at", "used_at", "type", "order_id", "status",
        };
        await src.CopyTableAsync("license_keys", "license_keys", lkCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            var key = Str(row, "key");
            var usedBy = StrOrNull(row, "used_by");
            var rawStatus = Str(row, "status");
            var status = rawStatus.Length == 0 ? (usedBy is null ? "unused" : "used") : rawStatus;
            if (usedBy is not null && status == "unused") status = "used";
            return (lkCols, new object?[]
            {
                Long(row, "id"), key, Str(row, "created_by"), usedBy, Int(row, "validity_minutes"), Str(row, "created_at"),
                Str(row, "expires_at"), StrOrNull(row, "used_at"), Str(row, "type", "temp"), NLong(row, "order_id"), status,
            }, false);
        }).ConfigureAwait(false);

        var dcCols = new[]
        {
            "id", "code", "family", "note", "permanent", "created_at", "expires_at", "max_uses", "used_count",
            "max_devices", "device_count", "status", "revoked_at", "last_used_at", "mode", "grace_expires_at",
            "created_by", "rotate_every_days", "superseded_by", "revoked_by",
        };
        await src.CopyTableAsync("download_codes", "download_codes", dcCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            var family = Str(row, "family", "temp");
            var expires = Str(row, "expires_at");
            var permanent = Raw(row, "permanent") is not null ? BoolInt(row, "permanent") : (family == "internal" || expires.Length == 0 ? 1 : 0);
            var revokedAt = Str(row, "revoked_at");
            var grace = Raw(row, "grace_expires_at") is not null ? Str(row, "grace_expires_at") : "";
            if (grace.Length == 0 && revokedAt.Length > 0)
            {
                var gh = Int(row, "grace_hours", 0);
                if (gh > 0 && DateTime.TryParseExact(revokedAt, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var rt))
                    grace = rt.AddHours(gh).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            return (dcCols, new object?[]
            {
                Long(row, "id"), Str(row, "code"), family, Str(row, "note"), permanent, Str(row, "created_at"), expires,
                Math.Max(0, Int(row, "max_uses")), Int(row, "used_count"), Math.Max(0, Int(row, "max_devices")), Int(row, "device_count"),
                Str(row, "status", "active"), revokedAt, Str(row, "last_used_at"), Str(row, "mode", "periodic"), grace,
                Str(row, "created_by"), Int(row, "rotate_every_days"), NLong(row, "superseded_by"), StrOrNull(row, "revoked_by"),
            }, false);
        }).ConfigureAwait(false);

        var dgCols = new[]
        {
            "id", "token_hash", "code_id", "version", "hwid", "ip", "ua", "created_at", "expires_at", "hit_count", "consumed_at",
        };
        await src.CopyTableAsync("download_grants", "download_grants", dgCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (dgCols, new object?[]
            {
                Long(row, "id"), Str(row, "token_hash"), Long(row, "code_id"), Str(row, "version"), Str(row, "hwid"), Str(row, "ip"),
                Str(row, "ua"), Str(row, "created_at"), Str(row, "expires_at"), Int(row, "hit_count"), Str(row, "consumed_at"),
            }, false);
        }).ConfigureAwait(false);

        await src.CopyTableAsync("app_flags", "app_flags", new[] { "key", "value", "updated_at", "updated_by" }, row =>
        {
            var key = Raw(row, "name") is not null ? Str(row, "name") : Str(row, "key");
            if (key.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (new[] { "key", "value", "updated_at", "updated_by" }, new object?[] { key, Str(row, "value"), Str(row, "updated_at"), Str(row, "updated_by") }, true);
        }).ConfigureAwait(false);

        await src.CopyTableAsync("token_versions", "token_versions", new[] { "openid", "version", "updated_at" }, row =>
        {
            var openid = Str(row, "openid");
            if (openid.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (new[] { "openid", "version", "updated_at" }, new object?[] { openid, Int(row, "version"), Str(row, "updated_at") }, false);
        }).ConfigureAwait(false);

        var bkCols = new[] { "id", "key", "created_by", "created_at", "expires_at", "status", "used_by", "used_at" };
        await src.CopyTableAsync("bind_keys", "bind_keys", bkCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (bkCols, new object?[]
            {
                Long(row, "id"), Str(row, "key"), Str(row, "created_by"), Str(row, "created_at"), Str(row, "expires_at"),
                Str(row, "status", "unused"), StrOrNull(row, "used_by"), StrOrNull(row, "used_at"),
            }, false);
        }).ConfigureAwait(false);
    }

    private static async Task ImportFontsDbAsync(string path, DestWriter w, List<string> warnings)
    {
        await using var src = await SourceDb.OpenAsync(path, "fonts.db", warnings).ConfigureAwait(false);
        src._writer = w;
        var fCols = new[]
        {
            "id", "sha256", "size", "ext", "family", "full_name", "ps_name", "aliases", "status", "glyphs",
            "variable", "license", "source_kind", "source_client_id", "created_at", "download_count",
        };
        await src.CopyTableAsync("fonts", "fonts", fCols, row =>
        {
            var id = Str(row, "id");
            if (id.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (fCols, new object?[]
            {
                id, Str(row, "sha256"), Long(row, "size"), Str(row, "ext"), StrOrNull(row, "family"), StrOrNull(row, "full_name"),
                StrOrNull(row, "ps_name"), Str(row, "aliases"), Str(row, "status", "ok"), Int(row, "glyphs"), BoolInt(row, "variable"),
                Str(row, "license", "unknown"), Str(row, "source_kind"), StrOrNull(row, "source_client_id"), Str(row, "created_at"),
                Int(row, "download_count"),
            }, false);
        }).ConfigureAwait(false);
        var fwCols = new[]
        {
            "key", "raw", "raws", "status", "font_id", "note", "first_seen", "last_seen", "request_count", "device_count",
        };
        await src.CopyTableAsync("font_wants", "font_wants", fwCols, row =>
        {
            var key = Str(row, "key");
            if (key.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (fwCols, new object?[]
            {
                key, Str(row, "raw"), Str(row, "raws"), Str(row, "status"), StrOrNull(row, "font_id"), StrOrNull(row, "note"),
                Str(row, "first_seen"), Str(row, "last_seen"), Int(row, "request_count"), Int(row, "device_count"),
            }, false);
        }).ConfigureAwait(false);
        var fwdCols = new[] { "key", "client_id", "first_seen", "last_seen", "hits" };
        await src.CopyTableAsync("font_want_devices", "font_want_devices", fwdCols, row =>
        {
            var key = Str(row, "key"); var cid = Str(row, "client_id");
            if (key.Length == 0 || cid.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (fwdCols, new object?[] { key, cid, Str(row, "first_seen"), Str(row, "last_seen"), Int(row, "hits") }, false);
        }).ConfigureAwait(false);
        var fhCols = new[] { "font_id", "client_id", "declared_at" };
        await src.CopyTableAsync("font_holds", "font_holds", fhCols, row =>
        {
            var fid = Str(row, "font_id"); var cid = Str(row, "client_id");
            if (fid.Length == 0 || cid.Length == 0) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (fhCols, new object?[] { fid, cid, Str(row, "declared_at") }, false);
        }).ConfigureAwait(false);
        var fdCols = new[] { "id", "font_id", "client_id", "at", "ok" };
        await src.CopyTableAsync("font_downloads", "font_downloads", fdCols, row =>
        {
            if (Raw(row, "id") is null) return (Array.Empty<string>(), Array.Empty<object?>(), false);
            return (fdCols, new object?[] { Long(row, "id"), Str(row, "font_id"), StrOrNull(row, "client_id"), Str(row, "at"), Int(row, "ok", 1) }, false);
        }).ConfigureAwait(false);
    }

    private static string JText(JsonNode? node, string def = "")
    {
        if (node is null) return def;
        if (node is JsonValue val)
        {
            if (val.TryGetValue<string>(out var s)) return s;
            if (val.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            return val.ToJsonString();
        }
        return node.ToJsonString();
    }

    private static int JInt(JsonNode? obj, string key, int def = 0)
    {
        if (obj is not JsonObject o || !o.TryGetPropertyValue(key, out var v) || v is null) return def;
        return ToInt(JText(v), def);
    }

    private static string JStr(JsonNode? obj, string key, string def = "")
        => obj is JsonObject o && o.TryGetPropertyValue(key, out var v) && v is not null ? JText(v, def) : def;

    private static bool? JBool(JsonNode? v)
    {
        if (v is null) return null;
        if (v is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b)) return b;
            if (jv.TryGetValue<long>(out var l)) return l != 0;
            if (jv.TryGetValue<double>(out var d)) return Math.Abs(d) > 0.000001;
        }
        var raw = JText(v).Trim().ToLowerInvariant();
        if (raw is "true" or "1" or "yes" or "on") return true;
        if (raw is "false" or "0" or "no" or "off") return false;
        return null;
    }

    private static bool? JBoolProp(JsonObject o, string key)
        => o.TryGetPropertyValue(key, out var v) ? JBool(v) : null;

    private static string JTimestamp(JsonNode? v)
    {
        if (v is null) return "";
        var raw = JText(v).Trim();
        if (raw.Length == 0) return "";
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d))
        {
            if (d <= 0) return "";
            try
            {
                var dto = d > 100000000000d
                    ? DateTimeOffset.FromUnixTimeMilliseconds((long)d)
                    : DateTimeOffset.FromUnixTimeSeconds((long)d);
                return dto.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException) { return ""; }
        }
        return raw;
    }

    private static async Task ImportJsonSourcesAsync(string? devicesPath, string? secretsPath, string? claimPath, string? securityPath, string? retentionPath, DestWriter w, List<string> warnings)
    {
        if (securityPath is not null)
        {
            var text = await File.ReadAllTextAsync(securityPath, Encoding.UTF8).ConfigureAwait(false);
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(text); } catch (JsonException ex) { throw new InvalidDataException($"security_config.json 不是合法 JSON: {ex.Message}", ex); }
            if (parsed is not JsonObject) throw new InvalidDataException("security_config.json 必须是 JSON 对象");
            var ts = File.GetLastWriteTimeUtc(securityPath);
            var tsText = new DateTimeOffset(DateTime.SpecifyKind(ts, DateTimeKind.Utc)).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            await w.PutAsync("app_flags", new[] { "key", "value", "updated_at" }, new object?[] { "security_config", text, tsText }, orReplace: true).ConfigureAwait(false);
        }
        if (retentionPath is not null)
        {
            var text = await File.ReadAllTextAsync(retentionPath, Encoding.UTF8).ConfigureAwait(false);
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(text); } catch (JsonException ex) { throw new InvalidDataException($"retention_config.json 不是合法 JSON: {ex.Message}", ex); }
            if (parsed is not JsonObject rc) throw new InvalidDataException("retention_config.json 必须是 JSON 对象");
            var days = Math.Max(0, JInt(rc, "days", 0));
            var hours = Math.Max(0, JInt(rc, "hours", 0));
            var ts = File.GetLastWriteTimeUtc(retentionPath);
            var tsText = new DateTimeOffset(DateTime.SpecifyKind(ts, DateTimeKind.Utc)).ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            await w.PutAsync("app_flags", new[] { "key", "value", "updated_at" }, new object?[] { "storage_retention_days", days.ToString(CultureInfo.InvariantCulture), tsText }, orReplace: true).ConfigureAwait(false);
            await w.PutAsync("app_flags", new[] { "key", "value", "updated_at" }, new object?[] { "storage_retention_hours", hours.ToString(CultureInfo.InvariantCulture), tsText }, orReplace: true).ConfigureAwait(false);
        }

        var claimMap = new Dictionary<string, (string ClaimedAt, string Owner)>(StringComparer.Ordinal);
        if (claimPath is not null)
        {
            var text = await File.ReadAllTextAsync(claimPath, Encoding.UTF8).ConfigureAwait(false);
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(text); } catch (JsonException ex) { throw new InvalidDataException($"printer_claim.json 不是合法 JSON: {ex.Message}", ex); }
            if (parsed is JsonObject co)
            {
                if (co["claiming_devices"] is JsonObject claiming)
                {
                    foreach (var kv in claiming)
                    {
                        if (kv.Value is JsonObject ce)
                            claimMap[kv.Key] = (JStr(ce, "claimed_at"), JStr(ce, "owner_name"));
                    }
                }
                else
                {
                    var old = JStr(co, "active_client_id");
                    if (old.Length > 0) claimMap[old] = (JStr(co, "claimed_at"), JStr(co, "owner_name"));
                }
            }
        }

        var deviceIds = new HashSet<string>(StringComparer.Ordinal);
        if (devicesPath is not null)
        {
            var text = await File.ReadAllTextAsync(devicesPath, Encoding.UTF8).ConfigureAwait(false);
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(text); } catch (JsonException ex) { throw new InvalidDataException($"devices.json 不是合法 JSON: {ex.Message}", ex); }
            if (parsed is not JsonObject devices) throw new InvalidDataException("devices.json 必须是 JSON 对象（client_id → 设备记录）");
            foreach (var kv in devices.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var cid = kv.Key.Trim();
                if (cid.Length == 0) continue;
                if (kv.Value is not JsonObject e)
                {
                    warnings.Add($"devices.json: 设备 {cid} 记录不是对象，跳过");
                    continue;
                }
                deviceIds.Add(cid);
                var claim = claimMap.TryGetValue(cid, out var ce) ? ce : ("", "");
                var claiming = claimMap.ContainsKey(cid) || JBoolProp(e, "claiming") == true;
                var claimedAt = claim.Item1.Length > 0 ? claim.Item1 : JStr(e, "claimed_at");
                var owner = JStr(e, "owner_name");
                if (owner.Length == 0 && claim.Item2.Length > 0) owner = claim.Item2;
                var firstSeen = JStr(e, "first_seen");
                var lastSeen = JStr(e, "last_seen");
                var stackDesired = e.ContainsKey("stack_desired") ? JBoolProp(e, "stack_desired") : null;
                await w.PutAsync("devices", new[]
                {
                    "client_id", "device_name", "first_seen", "last_seen", "claiming", "claimed_at", "owner_name",
                    "sched_proto", "stack_mode", "stack_pending", "stack_desired", "deleted_at",
                }, new object?[]
                {
                    cid, JStr(e, "device_name", cid), firstSeen, lastSeen, claiming ? 1 : 0, claimedAt, owner,
                    JInt(e, "sched_proto"), JBoolProp(e, "stack_mode") == true || JInt(e, "stack_mode") != 0 ? 1 : 0,
                    JBoolProp(e, "stack_pending") == true || JInt(e, "stack_pending") != 0 ? 1 : 0,
                    stackDesired is null ? null : stackDesired.Value ? 1 : 0, JStr(e, "deleted_at"),
                }).ConfigureAwait(false);

                var tokenHash = JStr(e, "token_hash");
                var issuedAt = JStr(e, "token_issued_at");
                var revokedAt = JStr(e, "revoked_at");
                if (tokenHash.Length > 0 || issuedAt.Length > 0 || revokedAt.Length > 0)
                {
                    var scopes = new List<string>();
                    if (e["scopes"] is JsonArray arr)
                    {
                        foreach (var it in arr)
                        {
                            var sc = JText(it).Trim().ToLowerInvariant();
                            if (sc is "print" or "admin" && !scopes.Contains(sc)) scopes.Add(sc);
                        }
                    }
                    if (scopes.Count == 0) scopes.AddRange(new[] { "print", "admin" });
                    await w.PutAsync("device_tokens", new[] { "client_id", "token_hash", "scopes", "label", "issued_at", "revoked_at" }, new object?[]
                    {
                        cid, tokenHash, string.Join(",", scopes), JStr(e, "label"), issuedAt.Length > 0 ? issuedAt : firstSeen, revokedAt,
                    }).ConfigureAwait(false);
                }

                if (e["printer"] is JsonObject printer)
                    await ImportDeviceCapabilitiesAsync(cid, printer, w).ConfigureAwait(false);
            }
        }

        if (secretsPath is not null)
        {
            var text = await File.ReadAllTextAsync(secretsPath, Encoding.UTF8).ConfigureAwait(false);
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(text); } catch (JsonException ex) { throw new InvalidDataException($"device_secrets.json 不是合法 JSON: {ex.Message}", ex); }
            if (parsed is not JsonObject secrets) throw new InvalidDataException("device_secrets.json 必须是 JSON 对象（设备哈希 → 凭证记录）");
            foreach (var kv in secrets.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (kv.Value is not JsonObject rec) continue;
                var hash = kv.Key;
                if (hash.Length == 0) continue;
                var issued = rec["issued_at_ts"] is not null ? JTimestamp(rec["issued_at_ts"]) : (rec["issued_at"] is not null ? JTimestamp(rec["issued_at"]) : "");
                var last = rec["last_used_at"] is not null ? JTimestamp(rec["last_used_at"]) : "";
                await w.PutAsync("device_credentials", new[] { "device_id_hash", "secret_hash", "issued_at", "last_used_at" }, new object?[]
                {
                    hash, JStr(rec, "secret_hash"), issued, last,
                }).ConfigureAwait(false);
            }
        }
    }

    private static async Task ImportDeviceCapabilitiesAsync(string cid, JsonObject printer, DestWriter w)
    {
        // 以打印队列为键（硬规矩 20）；同队列合并：manual > probe > unknown。
        var rows = new Dictionary<string, (string QueueName, string Display, string Driver, string Port, bool? Manual, string ManualBy, string ManualAt, bool? Probe, bool Probed, string ProbeAt)>(StringComparer.Ordinal);
        var topRaw = JStr(printer, "queue").Trim();
        var topKey = topRaw.ToLowerInvariant();
        if (topKey.Length > 0 || JStr(printer, "driver").Length > 0 || JStr(printer, "port").Length > 0
            || printer.ContainsKey("manual_auto_duplex") || printer.ContainsKey("probe_auto_duplex") || JStr(printer, "probe_at").Length > 0)
        {
            var manual = JBool(printer["manual_auto_duplex"]);
            var probe = JBool(printer["probe_auto_duplex"]);
            var probed = JStr(printer, "probe_at").Length > 0 || probe is not null;
            if (topKey.Length > 0 || manual is not null || probed)
                rows[topKey] = (topRaw, topRaw, JStr(printer, "driver"), JStr(printer, "port"), manual, JStr(printer, "manual_by"), JStr(printer, "manual_at"), probe, probed, JStr(printer, "probe_at"));
        }
        if (printer["queues"] is JsonObject queues)
        {
            foreach (var kv in queues)
            {
                if (kv.Value is not JsonObject qe) continue;
                var raw = kv.Key.Trim();
                var key = raw.ToLowerInvariant();
                if (key.Length == 0) continue;
                var manual = JBool(qe["manual_auto_duplex"]);
                var probe = JBool(qe["probe_auto_duplex"]);
                var probed = JStr(qe, "probe_at").Length > 0 || probe is not null;
                var legacyOk = key.Length > 0 && (topKey.Length == 0 || topKey == key);
                string manualBy = JStr(qe, "manual_by"), manualAt = JStr(qe, "manual_at"), probeAt = JStr(qe, "probe_at");
                if (manual is null && legacyOk)
                {
                    manual = JBool(printer["manual_auto_duplex"]);
                    if (manual is not null) { manualBy = JStr(printer, "manual_by"); manualAt = JStr(printer, "manual_at"); }
                }
                if (probe is null && legacyOk)
                {
                    probe = JBool(printer["probe_auto_duplex"]);
                    if (probe is not null) probed = true;
                    if (JStr(printer, "probe_at").Length > 0) probed = true;
                    if (probeAt.Length == 0) probeAt = JStr(printer, "probe_at");
                }
                var driver = JStr(qe, "driver"); var port = JStr(qe, "port");
                if (driver.Length == 0) driver = JStr(printer, "driver");
                if (port.Length == 0) port = JStr(printer, "port");
                rows[key] = (raw, raw, driver, port, manual, manualBy, manualAt, probe, probed, probeAt);
            }
        }
        foreach (var kv in rows.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            var r = kv.Value;
            bool? auto; string source; string updatedBy; string updatedAt;
            if (r.Manual is not null)
            {
                auto = r.Manual; source = "manual"; updatedBy = r.ManualBy; updatedAt = r.ManualAt;
            }
            else if (r.Probe is not null)
            {
                auto = r.Probe; source = "probe"; updatedBy = "probe"; updatedAt = r.ProbeAt;
            }
            else if (r.Probed)
            {
                auto = null; source = "probe"; updatedBy = "probe"; updatedAt = r.ProbeAt;
            }
            else
            {
                auto = null; source = "unknown"; updatedBy = ""; updatedAt = "";
            }
            await w.PutAsync("device_capabilities", new[]
            {
                "client_id", "queue_name", "auto_duplex", "source", "printer_name", "driver", "port", "updated_by", "updated_at",
            }, new object?[]
            {
                cid, kv.Key, auto is null ? null : auto.Value ? 1 : 0, source, r.Display, r.Driver, r.Port, updatedBy, updatedAt,
            }).ConfigureAwait(false);
        }
    }
}
