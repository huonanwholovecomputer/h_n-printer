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
    };
}
