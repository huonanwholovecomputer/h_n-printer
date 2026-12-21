#!/usr/bin/env bash
# Hn.Backend SQLite 在线备份（WAL 安全 sqlite3_backup API）+ integrity_check + 可选恢复演练。
# 仅模板/本机可跑；用法：backup-sqlite.sh <source.db> <dest.db> [--drill]
# 环境：DOTNET（默认 dotnet）、HN_BACKEND_DLL（默认 /opt/hn-backend/Hn.Backend.dll；本地可指向仓库 Release 产物）。
set -euo pipefail

if [ "$#" -lt 2 ]; then
  echo "usage: $0 <source.db> <dest.db> [--drill]" >&2
  exit 2
fi
SRC="$1"
DST="$2"
DRILL="${3:-}"
DOTNET="${DOTNET:-dotnet}"
DLL="${HN_BACKEND_DLL:-/opt/hn-backend/Hn.Backend.dll}"
if [ ! -f "$SRC" ]; then echo "source database not found: $SRC" >&2; exit 2; fi
if [ ! -f "$DLL" ]; then echo "Hn.Backend.dll not found: $DLL (set HN_BACKEND_DLL)" >&2; exit 2; fi
mkdir -p "$(dirname "$DST")"

# 备份工具仅调用 Microsoft.Data.Sqlite BackupDatabase（不会启动 web 服务/调度/转换）。
"$DOTNET" "$DLL" --sqlite-backup "$SRC" "$DST"
"$DOTNET" "$DLL" --sqlite-integrity "$DST"
echo "[backup] OK $(basename "$SRC") -> $DST ($(stat -c%s "$DST" 2>/dev/null || wc -c < "$DST") bytes)"

if [ "$DRILL" = "--drill" ]; then
  TMP="$(mktemp /tmp/hn-restore-drill.XXXXXX.db)"
  trap 'rm -f "$TMP"' EXIT
  cp "$DST" "$TMP"
  "$DOTNET" "$DLL" --sqlite-integrity "$TMP"
  echo "[drill] restore check passed on copy: $TMP"
fi

cat <<'STEPS'
恢复步骤（人工、停服务窗口；仅模板）：
  1) systemctl stop hn-backend && pgrep -af Hn.Backend | grep -v grep || true
  2) 把当前库与 -wal/-shm 一起 mv 到回滚目录（保留证据，不删除）
  3) 安装已验证备份到 HN_BACKEND_DB_PATH（同文件系统 mv 原子替换），chown hn-backend:hn-backend、chmod 0640
  4) 不要把旧 -wal/-shm 留在新库旁边（避免重放旧帧）
  5) systemctl start hn-backend；curl -fsS http://127.0.0.1:19388/healthz 与 /api/health（journal_mode=wal / schema_version=6）
STEPS
