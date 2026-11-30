#!/usr/bin/env bash
# 云端字体库 · 每月一次 COS 冷备（P2）
#
# 为什么要单独做：fonts/files/ 是 90~100 MB 的字体文件，不进每日 backup.sh（每天传
# 太浪费流量），但删了就得靠各设备重新上传。这里每月打一个包上传到 COS 的
# `fonts-cold/<YYYYMM>/`，保留最近 KEEP_MONTHS 个月。
#
# 备份内容（同一目录下三个对象）：
#   fonts-files-<YYYYMM>.tar.gz   字体文件目录（不含 fonts.db）
#   fonts-<YYYYMM>.db.gz          SQLite 一致性快照（用 backup API，不是 cp 活动库）
#   SHA256SUMS                    上述两个对象的校验和（恢复时先对它）
#
# 用法：
#   ./fonts_cos_backup.sh              # 正常备份 + 上传 + 清理旧月份
#   ./fonts_cos_backup.sh --dry-run    # 只打包、打印将要上传/删除什么，不动 COS
#   ./fonts_cos_backup.sh --no-upload  # 打包+校验，留在 STAGE_DIR 供人工检查
#
# 环境变量：FONTS_DIR（默认脚本旁 fonts/）、COSCMD（默认 venv/bin/coscmd）、
#           COS_PREFIX（默认 fonts-cold）、KEEP_MONTHS（默认 6）、STAMP（默认 date +%Y%m）。
# 退出码：0 成功；2 前置条件不满足；3 打包/校验失败；4 上传失败；5 清理失败。
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
FONTS_DIR="${FONTS_DIR:-$HERE/fonts}"
COSCMD="${COSCMD:-$HERE/venv/bin/coscmd}"
COS_PREFIX="${COS_PREFIX:-fonts-cold}"
KEEP_MONTHS="${KEEP_MONTHS:-6}"
STAMP="${STAMP:-$(date +%Y%m)}"

DRY_RUN=0
UPLOAD=1
for arg in "$@"; do
  case "$arg" in
    --dry-run) DRY_RUN=1 ;;
    --no-upload) UPLOAD=0 ;;
    -h|--help) sed -n '1,30p' "$0"; exit 0 ;;
    *) echo "[fonts-cos] 未知参数: $arg" >&2; exit 2 ;;
  esac
done

log() { echo "[fonts-cos $(date '+%F %T')] $*"; }

STAGE_DIR="${STAGE_DIR:-$(mktemp -d /tmp/hn-fonts-cos-XXXXXX)}"
mkdir -p "$STAGE_DIR"
FILES_ARCHIVE="$STAGE_DIR/fonts-files-$STAMP.tar.gz"
DB_ARCHIVE="$STAGE_DIR/fonts-$STAMP.db.gz"
SUMS="$STAGE_DIR/SHA256SUMS"
REMOTE_DIR="$COS_PREFIX/$STAMP"

cleanup() { rm -rf "$STAGE_DIR"; }
if [ "${KEEP_STAGE:-0}" != "1" ]; then trap cleanup EXIT; fi

if [ ! -d "$FONTS_DIR/files" ]; then
  log "字体目录不存在: $FONTS_DIR/files"
  exit 2
fi
if [ ! -f "$FONTS_DIR/fonts.db" ]; then
  log "字体库不存在: $FONTS_DIR/fonts.db"
  exit 2
fi
if [ "$UPLOAD" = "1" ] && [ "$DRY_RUN" = "0" ] && [ ! -x "$COSCMD" ]; then
  log "coscmd 不可执行: $COSCMD（先 pip install coscmd 并放好 ~/.cos.conf）"
  exit 2
fi

log "开始打包 $STAMP（KEEP_MONTHS=$KEEP_MONTHS）"
TAR_ARGS=(-czf "$FILES_ARCHIVE" -C "$FONTS_DIR" files)
tar "${TAR_ARGS[@]}"

# SQLite 一致性快照：活动库是 WAL，直接 cp 可能拿到半个事务；backup API 会处理锁。
"${PYTHON:-python3}" - "$FONTS_DIR/fonts.db" "$STAGE_DIR/fonts-$STAMP.db" <<'PY'
import sqlite3, sys
src, dst = sys.argv[1], sys.argv[2]
with sqlite3.connect(src, timeout=30) as s, sqlite3.connect(dst) as d:
    s.backup(d)
    row = d.execute("PRAGMA integrity_check").fetchone()
    if not row or row[0] != "ok":
        raise SystemExit("integrity_check 失败: %r" % (row,))
PY
gzip -9 -f "$STAGE_DIR/fonts-$STAMP.db"

(
  cd "$STAGE_DIR"
  sha256sum "$(basename "$FILES_ARCHIVE")" "$(basename "$DB_ARCHIVE")" > "$(basename "$SUMS")"
)
log "打包完成："
ls -l "$FILES_ARCHIVE" "$DB_ARCHIVE" "$SUMS" | sed 's/^/  /'

if [ "$DRY_RUN" = "1" ] || [ "$UPLOAD" = "0" ]; then
  log "未上传（dry-run/no-upload），产物在 $STAGE_DIR"
  if [ "$DRY_RUN" = "1" ]; then
    log "将会上传到 cos://$REMOTE_DIR/"
    exit 0
  fi
  trap - EXIT
  exit 0
fi

log "上传到 cos://$REMOTE_DIR/"
"$COSCMD" upload "$FILES_ARCHIVE" "$REMOTE_DIR/" || { log "上传字体包失败"; exit 4; }
"$COSCMD" upload "$DB_ARCHIVE" "$REMOTE_DIR/" || { log "上传数据库快照失败"; exit 4; }
"$COSCMD" upload "$SUMS" "$REMOTE_DIR/" || { log "上传校验和失败"; exit 4; }

# 复核：远端三个对象都在，且大小与本地一致（coscmd list 的列：name size class time）
REMOTE_LIST="$("$COSCMD" list "$REMOTE_DIR/" 2>/dev/null || true)"
for local_file in "$FILES_ARCHIVE" "$DB_ARCHIVE" "$SUMS"; do
  name="$(basename "$local_file")"
  size="$(stat -c '%s' "$local_file")"
  if ! printf '%s\n' "$REMOTE_LIST" | grep -q "$name"; then
    log "远端缺少 $name"
    exit 4
  fi
  if ! printf '%s\n' "$REMOTE_LIST" | grep "$name" | grep -q "$size"; then
    log "远端 $name 大小与本地不一致（本地 $size）"
    exit 4
  fi
done
log "上传复核通过（3 个对象）"

# 清理：按 <PREFIX>/<YYYYMM>/ 目录名找旧月份，保留最近 KEEP_MONTHS 个。
# 注意必须列前缀根目录（列当月子目录只能看到当月一个月）。
ROOT_LIST="$("$COSCMD" list "$COS_PREFIX/" 2>/dev/null || true)"
ALL_MONTHS="$(printf '%s\n' "$ROOT_LIST" | sed -n "s#.*$COS_PREFIX/\([0-9]\{6\}\)/.*#\1#p" | sort -u)"
if [ -n "$ALL_MONTHS" ]; then
  mapfile -t MONTHS < <(printf '%s\n' "$ALL_MONTHS" | sort -r)
  COUNT="${#MONTHS[@]}"
  log "远端共 $COUNT 个月份：${MONTHS[*]}"
  INDEX=0
  for month in "${MONTHS[@]}"; do
    INDEX=$((INDEX + 1))
    if [ "$INDEX" -le "$KEEP_MONTHS" ] || [ "$month" = "$STAMP" ]; then
      continue
    fi
    log "删除旧月份 $month"
    "$COSCMD" delete -r "$COS_PREFIX/$month/" -f || { log "删除 $month 失败"; exit 5; }
  done
else
  log "远端还没有月份目录"
fi

log "完成：$STAMP 已冷备"
