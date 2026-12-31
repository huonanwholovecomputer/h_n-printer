namespace Hn.Backend.Data;

/// <summary>
/// P4-02 迁移骨架：只读对照 mobile_apps/printer-backend/app.py 建表语句，先落核心基础表与基础设施表；
/// 领域补全/站点表在 P4-B 起按域追加新版本迁移（不修改已发布迁移，全部 IF NOT EXISTS 幂等）。
/// </summary>
public static class BackendMigrations
{
    public static readonly IReadOnlyList<BackendMigration> All = new[]
    {
        new BackendMigration(1, "p4a_core_base", """
            CREATE TABLE IF NOT EXISTS _hn_scheduler_lease (
                name       TEXT PRIMARY KEY,
                owner_id   TEXT NOT NULL,
                expires_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS files (
                id            TEXT PRIMARY KEY,
                original_name TEXT NOT NULL,
                saved_name    TEXT NOT NULL,
                path          TEXT NOT NULL,
                size          INTEGER NOT NULL,
                created_at    TEXT NOT NULL,
                page_count    INTEGER DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS orders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                file_id TEXT,
                file TEXT NOT NULL,
                copies INTEGER NOT NULL DEFAULT 1,
                status TEXT NOT NULL DEFAULT 'printing',
                created_at TEXT NOT NULL,
                openid TEXT DEFAULT '',
                duplex TEXT DEFAULT 'on',
                page_count INTEGER DEFAULT 1,
                price_per_page REAL DEFAULT 0.25,
                total_price REAL DEFAULT 0,
                is_free INTEGER DEFAULT 0,
                manual_status_by TEXT DEFAULT '',
                manual_status_at TEXT DEFAULT '',
                order_number TEXT DEFAULT '',
                remark TEXT DEFAULT '',
                delivery_enabled INTEGER DEFAULT 0,
                delivery_location TEXT DEFAULT '',
                delivery_percentage REAL DEFAULT 0,
                urgency TEXT DEFAULT '低',
                urgency_price REAL DEFAULT 0,
                cover_page INTEGER DEFAULT 0,
                cover_page_price REAL DEFAULT 0.10,
                pickup_address TEXT DEFAULT '',
                auto_print INTEGER DEFAULT 0,
                schedule_mode TEXT DEFAULT 'now',
                scheduled_at TEXT DEFAULT '',
                schedule_frozen INTEGER DEFAULT 0,
                schedule_frozen_at TEXT DEFAULT '',
                manual_user_by TEXT DEFAULT '',
                manual_user_at TEXT DEFAULT '',
                FOREIGN KEY (file_id) REFERENCES files(id)
            );
            CREATE TABLE IF NOT EXISTS order_files (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                order_id INTEGER NOT NULL,
                file_id TEXT,
                file_name TEXT NOT NULL,
                copies INTEGER DEFAULT 1,
                page_count INTEGER DEFAULT 1,
                price_per_page REAL DEFAULT 0.25,
                total_price REAL DEFAULT 0,
                is_free INTEGER DEFAULT 0,
                status TEXT NOT NULL DEFAULT 'printing',
                created_at TEXT NOT NULL,
                page_range TEXT DEFAULT '',
                operator_client TEXT DEFAULT '',
                duplex TEXT DEFAULT 'on',
                sort_index INTEGER DEFAULT 0,
                bundle_id TEXT DEFAULT '',
                bundle_label TEXT DEFAULT '',
                md_engine TEXT DEFAULT '',
                stage TEXT DEFAULT '',
                batch_id TEXT DEFAULT '',
                pass1_done_at TEXT DEFAULT '',
                sheets_expected INTEGER DEFAULT 0,
                sheets_counted INTEGER DEFAULT 0,
                FOREIGN KEY (order_id) REFERENCES orders(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_order_files_order ON order_files(order_id, sort_index, id);
            CREATE TABLE IF NOT EXISTS users (
                openid TEXT PRIMARY KEY,
                nickname TEXT DEFAULT '',
                avatar_path TEXT DEFAULT '',
                updated_at TEXT NOT NULL,
                role TEXT DEFAULT 'guest',
                temp_until TEXT DEFAULT NULL,
                theme_mode TEXT DEFAULT 'auto'
            );
            CREATE TABLE IF NOT EXISTS token_versions (
                openid TEXT PRIMARY KEY,
                version INTEGER NOT NULL DEFAULT 0,
                updated_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS app_flags (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS finance_config (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                data TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS bind_keys (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                key TEXT UNIQUE NOT NULL,
                created_by TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'unused',
                used_by TEXT DEFAULT NULL,
                used_at TEXT DEFAULT NULL
            );
            CREATE TABLE IF NOT EXISTS fonts (
                id TEXT PRIMARY KEY,
                sha256 TEXT NOT NULL UNIQUE,
                size INTEGER NOT NULL,
                ext TEXT NOT NULL,
                family TEXT,
                full_name TEXT,
                ps_name TEXT,
                aliases TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'ok',
                glyphs INTEGER DEFAULT 0,
                variable INTEGER DEFAULT 0,
                license TEXT DEFAULT 'unknown',
                source_kind TEXT NOT NULL,
                source_client_id TEXT,
                created_at TEXT NOT NULL,
                download_count INTEGER DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS font_wants (
                key TEXT PRIMARY KEY,
                raw TEXT NOT NULL,
                raws TEXT NOT NULL,
                status TEXT NOT NULL,
                font_id TEXT,
                note TEXT,
                first_seen TEXT NOT NULL,
                last_seen TEXT NOT NULL,
                request_count INTEGER DEFAULT 0,
                device_count INTEGER DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS font_want_devices (
                key TEXT,
                client_id TEXT,
                first_seen TEXT,
                last_seen TEXT,
                hits INTEGER DEFAULT 0,
                PRIMARY KEY (key, client_id)
            );
            CREATE TABLE IF NOT EXISTS font_holds (
                font_id TEXT,
                client_id TEXT,
                declared_at TEXT,
                PRIMARY KEY (font_id, client_id)
            );
            CREATE TABLE IF NOT EXISTS font_downloads (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                font_id TEXT NOT NULL,
                client_id TEXT,
                at TEXT NOT NULL,
                ok INTEGER DEFAULT 1
            );
            CREATE INDEX IF NOT EXISTS idx_fonts_status ON fonts(status);
            CREATE INDEX IF NOT EXISTS idx_font_wants_status ON font_wants(status, last_seen);
            """),
        new BackendMigration(2, "p4b_auth_users_pricing", """
            ALTER TABLE users ADD COLUMN bound_openid TEXT DEFAULT '';
            ALTER TABLE users ADD COLUMN removed_at TEXT DEFAULT NULL;
            ALTER TABLE users ADD COLUMN removed_by TEXT DEFAULT NULL;
            ALTER TABLE files ADD COLUMN openid TEXT DEFAULT '';
            CREATE TABLE IF NOT EXISTS license_keys (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                key TEXT UNIQUE NOT NULL,
                created_by TEXT NOT NULL,
                used_by TEXT DEFAULT NULL,
                validity_minutes INTEGER NOT NULL DEFAULT 5,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                used_at TEXT DEFAULT NULL,
                type TEXT DEFAULT 'temp',
                order_id INTEGER DEFAULT NULL,
                status TEXT DEFAULT 'unused'
            );
            CREATE INDEX IF NOT EXISTS idx_license_created_by ON license_keys(created_by, id DESC);
            CREATE INDEX IF NOT EXISTS idx_license_used_by ON license_keys(used_by, id DESC);
            CREATE TABLE IF NOT EXISTS user_removal_records (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                openid TEXT NOT NULL,
                removed_by TEXT NOT NULL,
                removed_at TEXT NOT NULL,
                previous_role TEXT NOT NULL DEFAULT '',
                reason TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_removal_openid ON user_removal_records(openid, id DESC);
            CREATE TABLE IF NOT EXISTS device_credentials (
                device_id_hash TEXT PRIMARY KEY,
                secret_hash TEXT NOT NULL,
                issued_at TEXT NOT NULL,
                last_used_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS device_tokens (
                client_id TEXT PRIMARY KEY,
                token_hash TEXT NOT NULL DEFAULT '',
                scopes TEXT NOT NULL,
                label TEXT NOT NULL DEFAULT '',
                issued_at TEXT NOT NULL,
                revoked_at TEXT NOT NULL DEFAULT ''
            );
            CREATE UNIQUE INDEX IF NOT EXISTS idx_device_tokens_hash ON device_tokens(token_hash) WHERE token_hash <> '';
            """),
        new BackendMigration(3, "p4c_orders_settlement_v3", """
            ALTER TABLE orders ADD COLUMN source TEXT DEFAULT 'wechat';
            ALTER TABLE orders ADD COLUMN owner_name TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN is_admin_print INTEGER DEFAULT 0;
            ALTER TABLE orders ADD COLUMN client_request_id TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN print_started_at TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN received_client TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN target_client TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN submitted_by_client TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN duplex_stage TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN duplex_note TEXT DEFAULT '';
            ALTER TABLE orders ADD COLUMN coverage_avg REAL DEFAULT 0;
            ALTER TABLE orders ADD COLUMN coverage_equiv REAL DEFAULT 0;
            ALTER TABLE orders ADD COLUMN coverage_pages INTEGER DEFAULT 0;
            ALTER TABLE orders ADD COLUMN coverage_source TEXT DEFAULT '';
            ALTER TABLE files ADD COLUMN md5 TEXT DEFAULT '';
            ALTER TABLE files ADD COLUMN page_count_verified INTEGER DEFAULT 0;
            ALTER TABLE files ADD COLUMN publisher_client TEXT DEFAULT '';
            ALTER TABLE files ADD COLUMN retention_hours INTEGER DEFAULT 0;
            ALTER TABLE order_files ADD COLUMN page_range_original TEXT DEFAULT '';
            ALTER TABLE order_files ADD COLUMN page_range_truncated INTEGER DEFAULT 0;
            ALTER TABLE order_files ADD COLUMN image_orientation TEXT DEFAULT 'auto';
            ALTER TABLE order_files ADD COLUMN simplex_pages TEXT DEFAULT '';
            ALTER TABLE order_files ADD COLUMN blank_tail_exclude INTEGER DEFAULT 0;
            ALTER TABLE order_files ADD COLUMN reject_reason TEXT DEFAULT '';
            ALTER TABLE order_files ADD COLUMN locked_at TEXT DEFAULT '';
            ALTER TABLE order_files ADD COLUMN last_operator_client TEXT DEFAULT '';
            ALTER TABLE order_files ADD COLUMN needs_repricing INTEGER DEFAULT 0;
            ALTER TABLE order_files ADD COLUMN page_count_verified INTEGER DEFAULT 1;
            ALTER TABLE finance_config ADD COLUMN rev INTEGER DEFAULT 0;
            CREATE TABLE IF NOT EXISTS print_runs (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                order_id        INTEGER NOT NULL,
                order_file_id   INTEGER NOT NULL DEFAULT 0,
                file_key        TEXT    NOT NULL DEFAULT '',
                client_run_id   TEXT    NOT NULL DEFAULT '',
                printed_at      TEXT    NOT NULL DEFAULT '',
                pages           INTEGER NOT NULL DEFAULT 0,
                blanks          INTEGER NOT NULL DEFAULT 0,
                cov_milli       TEXT    NOT NULL DEFAULT '',
                avg_cov         REAL    NOT NULL DEFAULT 0,
                equiv5          REAL    NOT NULL DEFAULT 0,
                estimated_pages INTEGER NOT NULL DEFAULT 0,
                source          TEXT    NOT NULL DEFAULT 'gdi',
                measured_at     TEXT    NOT NULL DEFAULT '',
                UNIQUE(order_id, order_file_id, file_key, client_run_id)
            );
            CREATE INDEX IF NOT EXISTS idx_print_runs_order ON print_runs(order_id);
            CREATE INDEX IF NOT EXISTS idx_print_runs_day ON print_runs(printed_at);
            CREATE INDEX IF NOT EXISTS idx_orders_openid_id ON orders(openid, id DESC);
            CREATE INDEX IF NOT EXISTS idx_orders_created ON orders(created_at, id);
            CREATE INDEX IF NOT EXISTS idx_orders_order_number ON orders(order_number);
            CREATE UNIQUE INDEX IF NOT EXISTS idx_orders_client_req ON orders(openid, client_request_id)
                WHERE client_request_id <> '' AND openid <> 'local';
            CREATE INDEX IF NOT EXISTS idx_order_files_status ON order_files(status, order_id);
            CREATE INDEX IF NOT EXISTS idx_finance_rev ON finance_config(id, rev);
            """),
        new BackendMigration(4, "p4d_files_fonts_downloads_v4", """
            ALTER TABLE files ADD COLUMN deleted_at TEXT DEFAULT '';
            ALTER TABLE files ADD COLUMN mime TEXT DEFAULT '';
            CREATE TABLE IF NOT EXISTS file_audit (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                ts TEXT NOT NULL,
                action TEXT NOT NULL DEFAULT '',
                result TEXT NOT NULL DEFAULT '',
                file_id TEXT NOT NULL DEFAULT '',
                openid TEXT NOT NULL DEFAULT '',
                actor TEXT NOT NULL DEFAULT '',
                task_id INTEGER,
                ip TEXT NOT NULL DEFAULT '',
                ext TEXT NOT NULL DEFAULT '',
                count INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_file_audit_ts ON file_audit(ts DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_file_audit_file ON file_audit(file_id, id DESC);
            CREATE TABLE IF NOT EXISTS local_order_thumbs (
                order_number TEXT NOT NULL,
                name_key TEXT NOT NULL,
                file_name TEXT NOT NULL,
                page INTEGER NOT NULL,
                fmt TEXT NOT NULL,
                bytes INTEGER NOT NULL,
                data BLOB NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(order_number, name_key, page)
            );
            CREATE TABLE IF NOT EXISTS cloud_file_thumbs (
                file_id TEXT NOT NULL,
                page INTEGER NOT NULL,
                fmt TEXT NOT NULL,
                bytes INTEGER NOT NULL,
                data BLOB NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(file_id, page)
            );
            CREATE TABLE IF NOT EXISTS file_previews (
                file_id TEXT NOT NULL,
                page INTEGER NOT NULL,
                size_tier TEXT NOT NULL DEFAULT 'z',
                fmt TEXT NOT NULL DEFAULT 'jpeg',
                bytes INTEGER NOT NULL,
                data BLOB NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY(file_id, page, size_tier, fmt)
            );
            CREATE TABLE IF NOT EXISTS file_preview_meta (
                file_id TEXT PRIMARY KEY,
                pages INTEGER NOT NULL DEFAULT 0,
                rendered INTEGER NOT NULL DEFAULT 0,
                source TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS download_codes (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                code TEXT NOT NULL UNIQUE,
                family TEXT NOT NULL DEFAULT 'temp',
                note TEXT NOT NULL DEFAULT '',
                permanent INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL DEFAULT '',
                max_uses INTEGER NOT NULL DEFAULT 0,
                used_count INTEGER NOT NULL DEFAULT 0,
                max_devices INTEGER NOT NULL DEFAULT 0,
                device_count INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL DEFAULT 'active',
                revoked_at TEXT NOT NULL DEFAULT '',
                last_used_at TEXT NOT NULL DEFAULT '',
                mode TEXT NOT NULL DEFAULT 'temp',
                grace_expires_at TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS download_grants (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                token_hash TEXT NOT NULL UNIQUE,
                code_id INTEGER NOT NULL,
                version TEXT NOT NULL DEFAULT '',
                hwid TEXT NOT NULL DEFAULT '',
                ip TEXT NOT NULL DEFAULT '',
                ua TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                hit_count INTEGER NOT NULL DEFAULT 0,
                consumed_at TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_download_grants_code ON download_grants(code_id, hwid);
            CREATE INDEX IF NOT EXISTS idx_download_grants_created ON download_grants(created_at);
            """),
        new BackendMigration(5, "p4e_devices_publisher_v5", """
            CREATE TABLE IF NOT EXISTS devices (
                client_id     TEXT PRIMARY KEY,
                device_name   TEXT NOT NULL DEFAULT '',
                first_seen    TEXT NOT NULL,
                last_seen     TEXT NOT NULL,
                claiming      INTEGER NOT NULL DEFAULT 0,
                claimed_at    TEXT NOT NULL DEFAULT '',
                owner_name    TEXT NOT NULL DEFAULT '',
                sched_proto   INTEGER NOT NULL DEFAULT 0,
                stack_mode    INTEGER NOT NULL DEFAULT 0,
                stack_pending INTEGER NOT NULL DEFAULT 0,
                stack_desired INTEGER,
                deleted_at    TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_devices_claiming ON devices(claiming, last_seen);
            CREATE TABLE IF NOT EXISTS device_capabilities (
                client_id    TEXT NOT NULL,
                queue_name   TEXT NOT NULL DEFAULT '',
                auto_duplex  INTEGER,
                source       TEXT NOT NULL DEFAULT 'unknown',
                printer_name TEXT NOT NULL DEFAULT '',
                driver       TEXT NOT NULL DEFAULT '',
                port         TEXT NOT NULL DEFAULT '',
                updated_by   TEXT NOT NULL DEFAULT '',
                updated_at   TEXT NOT NULL DEFAULT '',
                PRIMARY KEY(client_id, queue_name)
            );
            CREATE TABLE IF NOT EXISTS order_claims (
                order_file_id INTEGER PRIMARY KEY,
                client_id     TEXT NOT NULL,
                claimed_at    TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_order_claims_client ON order_claims(client_id);
            """),
        new BackendMigration(6, "p4f_admin_logs_station_v6", """
            CREATE TABLE IF NOT EXISTS app_logs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                at TEXT NOT NULL,
                level TEXT NOT NULL DEFAULT 'info',
                message TEXT NOT NULL DEFAULT '',
                source TEXT NOT NULL DEFAULT 'backend',
                client_id TEXT NOT NULL DEFAULT '',
                openid TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_app_logs_at ON app_logs(at DESC, id DESC);
            CREATE TABLE IF NOT EXISTS stations (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                location TEXT NOT NULL DEFAULT '',
                duplex TEXT NOT NULL DEFAULT 'none',
                capabilities TEXT NOT NULL DEFAULT '{}',
                auto_start INTEGER NOT NULL DEFAULT 0,
                panel INTEGER NOT NULL DEFAULT 0,
                paused INTEGER NOT NULL DEFAULT 0,
                pause_mode TEXT NOT NULL DEFAULT '',
                pause_reason TEXT NOT NULL DEFAULT '',
                registered_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS station_events (
                station_id TEXT NOT NULL,
                event_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                received_at TEXT NOT NULL,
                applied INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL DEFAULT '',
                response TEXT NOT NULL DEFAULT '{}',
                PRIMARY KEY(station_id, event_id)
            );
            CREATE TABLE IF NOT EXISTS station_task_progress (
                station_id TEXT NOT NULL,
                task_id INTEGER NOT NULL,
                stage TEXT NOT NULL DEFAULT '',
                status TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL,
                PRIMARY KEY(station_id, task_id)
            );
            """),
        new BackendMigration(7, "m4_order_color_nup_ppt_station_v7", """
            ALTER TABLE order_files ADD COLUMN color_mode TEXT NOT NULL DEFAULT 'grayscale';
            ALTER TABLE order_files ADD COLUMN pages_per_sheet INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE order_files ADD COLUMN "collate" INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE order_files ADD COLUMN ppt_options TEXT NOT NULL DEFAULT '{}';
            ALTER TABLE orders ADD COLUMN station_id TEXT NOT NULL DEFAULT '';
            ALTER TABLE stations ADD COLUMN owner_name TEXT NOT NULL DEFAULT '';
            ALTER TABLE stations ADD COLUMN status TEXT NOT NULL DEFAULT 'offline';
            ALTER TABLE stations ADD COLUMN schedule_json TEXT NOT NULL DEFAULT '{}';
            ALTER TABLE stations ADD COLUMN max_queue INTEGER NOT NULL DEFAULT 20;
            ALTER TABLE stations ADD COLUMN capabilities_json TEXT NOT NULL DEFAULT '{"auto_start":true,"duplex":"none","panel":false}';
            ALTER TABLE stations ADD COLUMN last_seen TEXT NOT NULL DEFAULT '';
            ALTER TABLE stations ADD COLUMN created_at TEXT NOT NULL DEFAULT '';
            CREATE TABLE IF NOT EXISTS station_commands (
                cmd_id        TEXT PRIMARY KEY,
                station_id    TEXT NOT NULL,
                command       TEXT NOT NULL,
                task_id       INTEGER NOT NULL DEFAULT 0,
                order_id      INTEGER NOT NULL DEFAULT 0,
                batch_id      TEXT NOT NULL DEFAULT '',
                payload_json  TEXT NOT NULL DEFAULT '{}',
                source        TEXT NOT NULL DEFAULT '',
                issued_by     TEXT NOT NULL DEFAULT '',
                status        TEXT NOT NULL DEFAULT 'pending',
                ack_message   TEXT NOT NULL DEFAULT '',
                ttl_seconds   INTEGER NOT NULL DEFAULT 60,
                created_at    TEXT NOT NULL,
                expires_at    TEXT NOT NULL,
                acked_at      TEXT NOT NULL DEFAULT ''
            );
            CREATE INDEX IF NOT EXISTS idx_station_commands_station_status
                ON station_commands(station_id, status, created_at);
            """),
        new BackendMigration(8, "m8_station_batches_and_audit_lossless_v8", """
            CREATE TABLE IF NOT EXISTS station_batches (
                batch_id        TEXT PRIMARY KEY,
                station_id      TEXT NOT NULL DEFAULT '',
                task_id         INTEGER NOT NULL DEFAULT 0,
                order_id        INTEGER NOT NULL DEFAULT 0,
                stage           TEXT NOT NULL DEFAULT 'planned',
                sheets_expected INTEGER NOT NULL DEFAULT 0,
                sheets_counted  INTEGER NOT NULL DEFAULT 0,
                printed_at      TEXT NOT NULL DEFAULT '',
                created_at      TEXT NOT NULL DEFAULT '',
                updated_at      TEXT NOT NULL DEFAULT ''
            );
            -- 旧 Python station_events 的完整历史列；新代码仍用 (station_id,event_id) 主键，
            -- 旧自增 id 作为历史身份保留（新插入为 NULL）。
            ALTER TABLE station_events ADD COLUMN id INTEGER;
            ALTER TABLE station_events ADD COLUMN dedupe_key TEXT NOT NULL DEFAULT '';
            ALTER TABLE station_events ADD COLUMN batch_id TEXT NOT NULL DEFAULT '';
            ALTER TABLE station_events ADD COLUMN order_id INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE station_events ADD COLUMN task_id INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE station_events ADD COLUMN fingerprint TEXT NOT NULL DEFAULT '';
            ALTER TABLE station_events ADD COLUMN outcome TEXT NOT NULL DEFAULT 'applied';
            ALTER TABLE station_events ADD COLUMN stage_before TEXT NOT NULL DEFAULT '';
            ALTER TABLE station_events ADD COLUMN stage_after TEXT NOT NULL DEFAULT '';
            ALTER TABLE station_events ADD COLUMN created_at TEXT NOT NULL DEFAULT '';
            ALTER TABLE download_codes ADD COLUMN created_by TEXT NOT NULL DEFAULT '';
            ALTER TABLE download_codes ADD COLUMN rotate_every_days INTEGER DEFAULT 0;
            ALTER TABLE download_codes ADD COLUMN superseded_by INTEGER DEFAULT NULL;
            ALTER TABLE download_codes ADD COLUMN revoked_by TEXT DEFAULT NULL;
            ALTER TABLE app_flags ADD COLUMN updated_by TEXT NOT NULL DEFAULT '';
            """),
    };
}
