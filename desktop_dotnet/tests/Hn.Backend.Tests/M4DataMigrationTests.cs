using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Hn.Backend.Data;
using Hn.Backend.Runtime;
using Microsoft.Data.Sqlite;

namespace Hn.Backend.Tests;

public class M4DataMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "hn-m4data-mig-" + Guid.NewGuid().ToString("N"));
    public M4DataMigrationTests() => Directory.CreateDirectory(_root);
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static async Task ExecAsync(string dbPath, string sql)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false,
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
        SqliteConnection.ClearAllPools();
    }

    private static async Task<List<string>> ColumnsAsync(string dbPath, string table)
    {
        var cols = new List<string>();
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) cols.Add(r.GetString(1));
        return cols;
    }

    private static async Task<Dictionary<string, object?>> RowAsync(string dbPath, string sql)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync(), "查询无结果: " + sql);
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < r.FieldCount; i++) result[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
        return result;
    }

    private static async Task<string> FileHashAsync(string path)
    {
        await Task.CompletedTask;
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    }

    [Fact]
    public async Task Schema_v6_upgrades_to_v8_losslessly_and_defaults_new_columns()
    {
        var dbPath = Path.Combine(_root, "legacy-v6.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await SqliteMigrator.ApplyAsync(factory, BackendMigrations.All.Where(m => m.Version <= 6));
        await ExecAsync(dbPath, """
            INSERT INTO orders(id,file,copies,status,created_at,openid,order_number,total_price)
                VALUES(1,'legacy.pdf',1,'sent','2026-12-29 10:00:00','local','HN-LEGACY-1',3.2);
            INSERT INTO order_files(id,order_id,file_name,copies,page_count,total_price,status,created_at,duplex,page_range,simplex_pages)
                VALUES(1,1,'legacy.pdf',2,6,3.2,'sent','2026-12-29 10:00:00','on','1-5','1');
            INSERT INTO stations(id,name,location,duplex,capabilities,auto_start,panel,paused,pause_mode,pause_reason,registered_at,updated_at)
                VALUES('st-old','Old Station','Room 1','auto','{"x":1}',1,1,1,'manual','wait','2026-12-01 08:00:00','2026-12-29 09:00:00');
            """);

        var info = await SqliteDatabase.InitializeAsync(factory);
        Assert.Equal(8, info.SchemaVersion);
        Assert.Contains("station_commands", info.Tables);
        Assert.Contains("stations", info.Tables);

        var orderFileCols = await ColumnsAsync(dbPath, "order_files");
        Assert.Contains("color_mode", orderFileCols);
        Assert.Contains("pages_per_sheet", orderFileCols);
        Assert.Contains("collate", orderFileCols);
        Assert.Contains("ppt_options", orderFileCols);
        var orderCols = await ColumnsAsync(dbPath, "orders");
        Assert.Contains("station_id", orderCols);
        var stationCols = await ColumnsAsync(dbPath, "stations");
        foreach (var c in new[] { "owner_name", "status", "schedule_json", "max_queue", "capabilities_json", "last_seen", "created_at" })
            Assert.Contains(c, stationCols);
        var cmdCols = await ColumnsAsync(dbPath, "station_commands");
        Assert.Equal(new[]
        {
            "cmd_id", "station_id", "command", "task_id", "order_id", "batch_id", "payload_json", "source", "issued_by",
            "status", "ack_message", "ttl_seconds", "created_at", "expires_at", "acked_at",
        }, cmdCols);

        var of = await RowAsync(dbPath, "SELECT * FROM order_files WHERE id=1");
        Assert.Equal("legacy.pdf", of["file_name"]);
        Assert.Equal(6, Convert.ToInt32(of["page_count"]));
        Assert.Equal(3.2, Convert.ToDouble(of["total_price"]), 6);
        Assert.Equal("1-5", of["page_range"]);
        Assert.Equal("grayscale", of["color_mode"]);
        Assert.Equal(1, Convert.ToInt32(of["pages_per_sheet"]));
        Assert.Equal(1, Convert.ToInt32(of["collate"]));
        Assert.Equal("{}", of["ppt_options"]);

        var order = await RowAsync(dbPath, "SELECT * FROM orders WHERE id=1");
        Assert.Equal("HN-LEGACY-1", order["order_number"]);
        Assert.Equal("", order["station_id"]);

        var station = await RowAsync(dbPath, "SELECT * FROM stations WHERE id='st-old'");
        Assert.Equal("Old Station", station["name"]);
        Assert.Equal("Room 1", station["location"]);
        Assert.Equal("auto", station["duplex"]);
        Assert.Equal("{\"x\":1}", station["capabilities"]);
        Assert.Equal(1, Convert.ToInt32(station["auto_start"]));
        Assert.Equal(1, Convert.ToInt32(station["panel"]));
        Assert.Equal(1, Convert.ToInt32(station["paused"]));
        Assert.Equal("manual", station["pause_mode"]);
        Assert.Equal("wait", station["pause_reason"]);
        Assert.Equal("2026-12-01 08:00:00", station["registered_at"]);
        Assert.Equal("2026-12-29 09:00:00", station["updated_at"]);
        Assert.Equal("", station["owner_name"]);
        Assert.Equal("offline", station["status"]);
        Assert.Equal("{}", station["schedule_json"]);
        Assert.Equal(20, Convert.ToInt32(station["max_queue"]));
        Assert.Equal("{\"auto_start\":true,\"duplex\":\"none\",\"panel\":false}", station["capabilities_json"]);
        Assert.Equal("", station["last_seen"]);
        Assert.Equal("", station["created_at"]);

        var index = await RowAsync(dbPath, "SELECT name FROM sqlite_master WHERE type='index' AND name='idx_station_commands_station_status'");
        Assert.Equal("idx_station_commands_station_status", index["name"]);
    }

    [Fact]
    public async Task Fresh_database_has_v8_schema_and_station_commands()
    {
        var dbPath = Path.Combine(_root, "fresh.db");
        var factory = new SqliteConnectionFactory(dbPath);
        var info = await SqliteDatabase.InitializeAsync(factory);
        Assert.Equal(8, info.SchemaVersion);
        Assert.Equal("wal", info.JournalMode);
        Assert.Contains("station_commands", info.Tables);
        Assert.Contains("station_batches", info.Tables);
        var stationCols = await ColumnsAsync(dbPath, "stations");
        foreach (var c in new[] { "owner_name", "status", "schedule_json", "max_queue", "capabilities_json", "last_seen", "created_at" })
            Assert.Contains(c, stationCols);
        var eventCols = await ColumnsAsync(dbPath, "station_events");
        foreach (var c in new[] { "id", "dedupe_key", "batch_id", "order_id", "task_id", "fingerprint", "outcome", "stage_before", "stage_after", "created_at" })
            Assert.Contains(c, eventCols);
        var codeCols = await ColumnsAsync(dbPath, "download_codes");
        foreach (var c in new[] { "created_by", "rotate_every_days", "superseded_by", "revoked_by" })
            Assert.Contains(c, codeCols);
        Assert.Contains("updated_by", await ColumnsAsync(dbPath, "app_flags"));
    }

    [Fact]
    public async Task Python_migrator_maps_new_order_fields_stations_commands_and_mime()
    {
        var src = Path.Combine(_root, "python-src");
        Directory.CreateDirectory(src);
        var ordersDb = Path.Combine(src, "orders.db");
        await ExecAsync(ordersDb, """
            CREATE TABLE files (id TEXT PRIMARY KEY, original_name TEXT NOT NULL, saved_name TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, created_at TEXT NOT NULL, page_count INTEGER DEFAULT 0);
            CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, file_id TEXT, file TEXT NOT NULL, copies INTEGER NOT NULL DEFAULT 1, status TEXT NOT NULL DEFAULT 'printing',
                created_at TEXT NOT NULL, openid TEXT DEFAULT '', duplex TEXT DEFAULT 'on', page_count INTEGER DEFAULT 1, price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0,
                is_free INTEGER DEFAULT 0, order_number TEXT DEFAULT '', remark TEXT DEFAULT '', source TEXT DEFAULT 'wechat', owner_name TEXT DEFAULT '',
                is_admin_print INTEGER DEFAULT 0, station_id TEXT DEFAULT '');
            CREATE TABLE order_files (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL, file_id TEXT, file_name TEXT NOT NULL, copies INTEGER DEFAULT 1, page_count INTEGER DEFAULT 1,
                price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0, is_free INTEGER DEFAULT 0, status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL,
                page_range TEXT DEFAULT '', operator_client TEXT DEFAULT '', duplex TEXT DEFAULT 'on', sort_index INTEGER DEFAULT 0, bundle_id TEXT DEFAULT '', bundle_label TEXT DEFAULT '',
                md_engine TEXT DEFAULT '', stage TEXT DEFAULT '', batch_id TEXT DEFAULT '', pass1_done_at TEXT DEFAULT '', sheets_expected INTEGER DEFAULT 0, sheets_counted INTEGER DEFAULT 0,
                image_orientation TEXT DEFAULT 'auto', simplex_pages TEXT DEFAULT '', blank_tail_exclude INTEGER DEFAULT 0, reject_reason TEXT DEFAULT '', locked_at TEXT DEFAULT '',
                last_operator_client TEXT DEFAULT '', needs_repricing INTEGER DEFAULT 0, page_count_verified INTEGER DEFAULT 0,
                color_mode TEXT DEFAULT 'grayscale', pages_per_sheet INTEGER DEFAULT 1, "collate" INTEGER DEFAULT NULL, is_collated INTEGER DEFAULT 1, ppt_options TEXT DEFAULT '{}');
            CREATE TABLE stations (id TEXT PRIMARY KEY, name TEXT NOT NULL DEFAULT '', owner_name TEXT NOT NULL DEFAULT '', location TEXT NOT NULL DEFAULT '',
                status TEXT NOT NULL DEFAULT 'offline', pause_reason TEXT NOT NULL DEFAULT '', schedule_json TEXT NOT NULL DEFAULT '{}', max_queue INTEGER NOT NULL DEFAULT 20,
                capabilities_json TEXT NOT NULL DEFAULT '{"auto_start":true,"duplex":"none","panel":false}', auto_start INTEGER NOT NULL DEFAULT 1, last_seen TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT '', updated_at TEXT NOT NULL DEFAULT '');
            CREATE TABLE station_commands (cmd_id TEXT PRIMARY KEY, station_id TEXT NOT NULL, command TEXT NOT NULL, task_id INTEGER NOT NULL DEFAULT 0,
                order_id INTEGER NOT NULL DEFAULT 0, batch_id TEXT NOT NULL DEFAULT '', payload_json TEXT NOT NULL DEFAULT '{}', source TEXT NOT NULL DEFAULT '',
                issued_by TEXT NOT NULL DEFAULT '', status TEXT NOT NULL DEFAULT 'pending', ack_message TEXT NOT NULL DEFAULT '', ttl_seconds INTEGER NOT NULL DEFAULT 60,
                created_at TEXT NOT NULL, expires_at TEXT NOT NULL, acked_at TEXT NOT NULL DEFAULT '');

            INSERT INTO files(id,original_name,saved_name,path,size,created_at,page_count) VALUES
                ('f-wps','a.wps','a.wps','uploads/a.wps',10,'2026-12-29 10:00:00',1),
                ('f-et','b.et','b.et','uploads/b.et',10,'2026-12-29 10:00:00',1),
                ('f-rtf','c.rtf','c.rtf','uploads/c.rtf',10,'2026-12-29 10:00:00',1),
                ('f-dps','d.dps','d.dps','uploads/d.dps',10,'2026-12-29 10:00:00',1),
                ('f-odp','e.odp','e.odp','uploads/e.odp',10,'2026-12-29 10:00:00',1),
                ('f-pdf','f.pdf','f.pdf','uploads/f.pdf',10,'2026-12-29 10:00:00',1);
            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid,order_number,source,owner_name,station_id)
                VALUES(1,'f-pdf','poster.pdf',1,'queued','2026-12-29 10:00:00','TEST-PY-USER','HN-PY-1','wechat','OwnerPy','st-py');
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,total_price,status,created_at,duplex,page_range,simplex_pages,
                color_mode,pages_per_sheet,"collate",is_collated,ppt_options,page_count_verified)
                VALUES(1,1,'f-pdf','poster.pdf',1,8,0.6,'queued','2026-12-29 10:00:00','on','','',
                    'color',4,0,1,' { "handout" : 2, "slides" : [1,2] } ',1);
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,total_price,status,created_at,duplex,page_range,simplex_pages,
                color_mode,pages_per_sheet,"collate",is_collated,ppt_options,page_count_verified)
                VALUES(2,1,'f-pdf','notes.pptx',1,4,1.2,'queued','2026-12-29 10:00:00','on','','',
                    ' COLOR ',16,NULL,0,NULL,0);
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,total_price,status,created_at,duplex,page_range,simplex_pages,
                color_mode,pages_per_sheet,"collate",is_collated,ppt_options,page_count_verified)
                VALUES(3,1,'f-pdf','plain.pdf',1,2,0.4,'queued','2026-12-29 10:00:00','off','','',
                    NULL,NULL,NULL,1,'',1);
            INSERT INTO stations(id,name,owner_name,location,status,pause_reason,schedule_json,max_queue,capabilities_json,auto_start,last_seen,created_at,updated_at)
                VALUES('st-py','Py Station','Owner Py','Hall','paused','paper','{"mon":{"open":"08:00"}}',35,
                    '{"auto_start":true,"duplex":"auto","panel":true}',1,'2026-12-29 10:00:00','2026-12-01 08:00:00','2026-12-29 10:00:00');
            INSERT INTO station_commands(cmd_id,station_id,command,task_id,order_id,batch_id,payload_json,source,issued_by,status,ack_message,ttl_seconds,created_at,expires_at,acked_at)
                VALUES('cmd-1','st-py','pause',7,1,'b1','{"reason":"paper"}','admin','Owner Py','acked','ok',90,'2026-12-29 10:00:00','2026-12-29 10:01:30','2026-12-29 10:00:10');
            """);
        var beforeHash = await FileHashAsync(ordersDb);
        var dst = Path.Combine(_root, "migrated-python.db");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src, dst }, stdout, stderr);
        Assert.True(exit == 0, $"migrate exit={exit} stderr={stderr} stdout={stdout}");
        Assert.Equal(beforeHash, await FileHashAsync(ordersDb));

        var row1 = await RowAsync(dst, "SELECT * FROM order_files WHERE id=1");
        Assert.Equal("color", row1["color_mode"]);
        Assert.Equal(4, Convert.ToInt32(row1["pages_per_sheet"]));
        Assert.Equal(0, Convert.ToInt32(row1["collate"]));
        Assert.Equal("{\"handout\":2,\"slides\":[1,2]}", row1["ppt_options"]);
        var row2 = await RowAsync(dst, "SELECT * FROM order_files WHERE id=2");
        Assert.Equal("color", row2["color_mode"]);
        Assert.Equal(16, Convert.ToInt32(row2["pages_per_sheet"]));
        Assert.Equal(0, Convert.ToInt32(row2["collate"]));
        Assert.Equal("{}", row2["ppt_options"]);
        var row3 = await RowAsync(dst, "SELECT * FROM order_files WHERE id=3");
        Assert.Equal("grayscale", row3["color_mode"]);
        Assert.Equal(1, Convert.ToInt32(row3["pages_per_sheet"]));
        Assert.Equal(1, Convert.ToInt32(row3["collate"]));
        Assert.Equal("{}", row3["ppt_options"]);

        var order = await RowAsync(dst, "SELECT * FROM orders WHERE id=1");
        Assert.Equal("st-py", order["station_id"]);

        var station = await RowAsync(dst, "SELECT * FROM stations WHERE id='st-py'");
        Assert.Equal("Owner Py", station["owner_name"]);
        Assert.Equal("paused", station["status"]);
        Assert.Equal("{\"mon\":{\"open\":\"08:00\"}}", station["schedule_json"]);
        Assert.Equal(35, Convert.ToInt32(station["max_queue"]));
        Assert.Equal("{\"auto_start\":true,\"duplex\":\"auto\",\"panel\":true}", station["capabilities_json"]);
        Assert.Equal("auto", station["duplex"]);
        Assert.Equal("{\"auto_start\":true,\"duplex\":\"auto\",\"panel\":true}", station["capabilities"]);
        Assert.Equal(1, Convert.ToInt32(station["paused"]));
        Assert.Equal(1, Convert.ToInt32(station["panel"]));
        Assert.Equal("2026-12-01 08:00:00", station["registered_at"]);
        Assert.Equal("2026-12-01 08:00:00", station["created_at"]);
        Assert.Equal("2026-12-29 10:00:00", station["last_seen"]);
        Assert.Equal("2026-12-29 10:00:00", station["updated_at"]);

        var cmd = await RowAsync(dst, "SELECT * FROM station_commands WHERE cmd_id='cmd-1'");
        Assert.Equal("st-py", cmd["station_id"]);
        Assert.Equal("pause", cmd["command"]);
        Assert.Equal(7L, Convert.ToInt64(cmd["task_id"]));
        Assert.Equal(1L, Convert.ToInt64(cmd["order_id"]));
        Assert.Equal("b1", cmd["batch_id"]);
        Assert.Equal("{\"reason\":\"paper\"}", cmd["payload_json"]);
        Assert.Equal("admin", cmd["source"]);
        Assert.Equal("Owner Py", cmd["issued_by"]);
        Assert.Equal("acked", cmd["status"]);
        Assert.Equal("ok", cmd["ack_message"]);
        Assert.Equal(90L, Convert.ToInt64(cmd["ttl_seconds"]));
        Assert.Equal("2026-12-29 10:00:00", cmd["created_at"]);
        Assert.Equal("2026-12-29 10:01:30", cmd["expires_at"]);
        Assert.Equal("2026-12-29 10:00:10", cmd["acked_at"]);

        var expectedMimes = new Dictionary<string, string>
        {
            ["f-wps"] = "application/vnd.ms-works",
            ["f-et"] = "application/vnd.ms-excel",
            ["f-rtf"] = "application/rtf",
            ["f-dps"] = "application/vnd.ms-powerpoint",
            ["f-odp"] = "application/vnd.oasis.opendocument.presentation",
            ["f-pdf"] = "application/pdf",
        };
        foreach (var kv in expectedMimes)
        {
            var f = await RowAsync(dst, $"SELECT * FROM files WHERE id='{kv.Key}'");
            Assert.Equal(kv.Value, f["mime"]);
        }
    }

    [Fact]
    public async Task Python_migrator_defaults_missing_new_columns_and_accepts_old_csharp_stations()
    {
        var src = Path.Combine(_root, "old-src");
        Directory.CreateDirectory(src);
        var ordersDb = Path.Combine(src, "orders.db");
        await ExecAsync(ordersDb, """
            CREATE TABLE files (id TEXT PRIMARY KEY, original_name TEXT NOT NULL, saved_name TEXT NOT NULL, path TEXT NOT NULL, size INTEGER NOT NULL, created_at TEXT NOT NULL, page_count INTEGER DEFAULT 0);
            CREATE TABLE orders (id INTEGER PRIMARY KEY AUTOINCREMENT, file_id TEXT, file TEXT NOT NULL, copies INTEGER NOT NULL DEFAULT 1, status TEXT NOT NULL DEFAULT 'printing',
                created_at TEXT NOT NULL, openid TEXT DEFAULT '', duplex TEXT DEFAULT 'on', page_count INTEGER DEFAULT 1, price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0,
                is_free INTEGER DEFAULT 0, order_number TEXT DEFAULT '', remark TEXT DEFAULT '', source TEXT DEFAULT 'local', owner_name TEXT DEFAULT '');
            CREATE TABLE order_files (id INTEGER PRIMARY KEY AUTOINCREMENT, order_id INTEGER NOT NULL, file_id TEXT, file_name TEXT NOT NULL, copies INTEGER DEFAULT 1, page_count INTEGER DEFAULT 1,
                price_per_page REAL DEFAULT 0.25, total_price REAL DEFAULT 0, is_free INTEGER DEFAULT 0, status TEXT NOT NULL DEFAULT 'printing', created_at TEXT NOT NULL,
                page_range TEXT DEFAULT '', operator_client TEXT DEFAULT '', duplex TEXT DEFAULT 'on', sort_index INTEGER DEFAULT 0, bundle_id TEXT DEFAULT '', bundle_label TEXT DEFAULT '',
                md_engine TEXT DEFAULT '', stage TEXT DEFAULT '', batch_id TEXT DEFAULT '', pass1_done_at TEXT DEFAULT '', sheets_expected INTEGER DEFAULT 0, sheets_counted INTEGER DEFAULT 0,
                image_orientation TEXT DEFAULT 'auto', simplex_pages TEXT DEFAULT '', blank_tail_exclude INTEGER DEFAULT 0, reject_reason TEXT DEFAULT '', locked_at TEXT DEFAULT '',
                last_operator_client TEXT DEFAULT '', needs_repricing INTEGER DEFAULT 0, page_count_verified INTEGER DEFAULT 0);
            CREATE TABLE stations (id TEXT PRIMARY KEY, name TEXT NOT NULL, location TEXT NOT NULL DEFAULT '', duplex TEXT NOT NULL DEFAULT 'none',
                capabilities TEXT NOT NULL DEFAULT '{}', auto_start INTEGER NOT NULL DEFAULT 0, panel INTEGER NOT NULL DEFAULT 0, paused INTEGER NOT NULL DEFAULT 0,
                pause_mode TEXT NOT NULL DEFAULT '', pause_reason TEXT NOT NULL DEFAULT '', registered_at TEXT NOT NULL, updated_at TEXT NOT NULL);
            INSERT INTO files(id,original_name,saved_name,path,size,created_at,page_count) VALUES('old-f','legacy.pdf','legacy.pdf','uploads/legacy.pdf',10,'2026-12-29 10:00:00',3);
            INSERT INTO orders(id,file_id,file,copies,status,created_at,openid,order_number,total_price) VALUES(1,'old-f','legacy.pdf',1,'sent','2026-12-29 10:00:00','local','HN-OLD-1',0.6);
            INSERT INTO order_files(id,order_id,file_id,file_name,copies,page_count,total_price,status,created_at,duplex,page_range,simplex_pages)
                VALUES(1,1,'old-f','legacy.pdf',1,3,0.6,'sent','2026-12-29 10:00:00','on','','');
            INSERT INTO stations(id,name,location,duplex,capabilities,auto_start,panel,paused,pause_mode,pause_reason,registered_at,updated_at)
                VALUES('st-cs','OldCS','L','manual','{"legacy":true}',1,0,1,'auto','jam','2026-11-01 08:00:00','2026-12-01 09:00:00');
            """);
        var beforeHash = await FileHashAsync(ordersDb);
        var dst = Path.Combine(_root, "migrated-old.db");
        var exit = await PythonDbMigrator.RunAsync(new[] { "--migrate-python-db", src, dst }, new StringWriter(), new StringWriter());
        Assert.Equal(0, exit);
        Assert.Equal(beforeHash, await FileHashAsync(ordersDb));

        var of = await RowAsync(dst, "SELECT * FROM order_files WHERE id=1");
        Assert.Equal("grayscale", of["color_mode"]);
        Assert.Equal(1, Convert.ToInt32(of["pages_per_sheet"]));
        Assert.Equal(1, Convert.ToInt32(of["collate"]));
        Assert.Equal("{}", of["ppt_options"]);
        var order = await RowAsync(dst, "SELECT * FROM orders WHERE id=1");
        Assert.Equal("", order["station_id"]);

        var st = await RowAsync(dst, "SELECT * FROM stations WHERE id='st-cs'");
        Assert.Equal("OldCS", st["name"]);
        Assert.Equal("manual", st["duplex"]);
        Assert.Equal("{\"legacy\":true}", st["capabilities"]);
        Assert.Equal("{\"legacy\":true}", st["capabilities_json"]);
        Assert.Equal(1, Convert.ToInt32(st["auto_start"]));
        Assert.Equal(0, Convert.ToInt32(st["panel"]));
        Assert.Equal(1, Convert.ToInt32(st["paused"]));
        Assert.Equal("auto", st["pause_mode"]);
        Assert.Equal("jam", st["pause_reason"]);
        Assert.Equal("2026-11-01 08:00:00", st["registered_at"]);
        Assert.Equal("2026-11-01 08:00:00", st["created_at"]);
        Assert.Equal("2026-12-01 09:00:00", st["updated_at"]);
        Assert.Equal("", st["owner_name"]);
        Assert.Equal("paused", st["status"]);
        Assert.Equal("{}", st["schedule_json"]);
        Assert.Equal(20, Convert.ToInt32(st["max_queue"]));
        Assert.Equal("", st["last_seen"]);
        var cmdCount = await RowAsync(dst, "SELECT COUNT(*) AS n FROM station_commands");
        Assert.Equal(0L, Convert.ToInt64(cmdCount["n"]));
    }
}
