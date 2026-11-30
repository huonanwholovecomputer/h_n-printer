#!/bin/bash
# ============================================================
# HN 云打印 — 数据库备份（S2-06 重构版，2026-10-23）
#
# 用法：
#   bash backup.sh                 # 备份 orders.db + users.db + fonts/fonts.db
#   bash backup.sh --restore-check # 备份后立刻把各库恢复到临时目录并核对（恢复演练）
#
# 可用环境变量覆盖（验收脚本靠它在临时目录里跑）：
#   PROJECT_DIR          默认 /opt/printer-backend
#   BACKUP_DIR           默认 $PROJECT_DIR/backups
#   RETENTION_DAYS       默认 7（按 mtime 清旧备份）
#   BACKUP_GPG_RECIPIENT 可选；配了就 gpg --encrypt 成 .gz.gpg 并**删掉明文 .gz**（静态加密）
#   BACKUP_REMOTE        可选；如 root@backup-host:/srv/hn-backups/（配了就 scp 一份 == 异地）
#   PYTHON               可选；默认自动探测 $PROJECT_DIR/venv/bin/python → python3 → python
#
# 为什么不再用 `cp`：库是 WAL 模式，最近的写入可能**只在 orders.db-wal 里**，`cp orders.db`
# 拿到的是"上一次检查点"的快照（丢最近订单，文件本身还可能处于不一致状态）。这里一律用
# SQLite 的在线 backup API（WAL 安全、不阻塞读写），备份完立刻做 integrity_check。
#
# crontab 建议：
#   0 3 * * * /home/printer-backend/backup.sh >> /var/log/printer-backup.log 2>&1
# ============================================================
set -euo pipefail

# 缺省 = **脚本自己所在的目录**（生产在 /home/printer-backend、文档旧版写的是 /opt，
# 写死某个路径会在换部署位置后"静默备份 0 个库"——2026-10-23 生产实测踩到过）。
PROJECT_DIR="${PROJECT_DIR:-$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)}"
BACKUP_DIR="${BACKUP_DIR:-$PROJECT_DIR/backups}"
RETENTION_DAYS="${RETENTION_DAYS:-7}"
# 字体库是独立 fonts.db（P0，2026-11-29）：与订单库分开是为了互不牵连，但**要一起备份**
# —— 丢了它，已上传的字体文件还在、引用关系却没了，设备会重新把缺字上报一遍。
DB_FILES=(orders.db users.db fonts/fonts.db)
TS=$(date +"%Y%m%d_%H%M%S")
LOG_TS() { date '+%Y-%m-%d %H:%M:%S'; }

if [[ -z "${PYTHON:-}" ]]; then
  if [[ -x "$PROJECT_DIR/venv/bin/python" ]]; then PYTHON="$PROJECT_DIR/venv/bin/python"
  elif command -v python3 >/dev/null 2>&1; then PYTHON=python3
  else PYTHON=python; fi
fi

mkdir -p "$BACKUP_DIR"

echo "[$(LOG_TS)] 开始备份 → $BACKUP_DIR（retention=${RETENTION_DAYS}d）"

PRODUCED=()
for db in "${DB_FILES[@]}"; do
  SRC="$PROJECT_DIR/$db"
  if [[ ! -f "$SRC" ]]; then
    echo "[$(LOG_TS)] 跳过（不存在）：$db"
    continue
  fi
  OUT="$BACKUP_DIR/$(basename "${db%.db}")_${TS}.db"
  # SQLite 在线备份 API：一致性快照，WAL 里未 checkpoint 的写入也会包含
  "$PYTHON" - "$SRC" "$OUT" <<'PY'
import sqlite3, sys
src_path, dst_path = sys.argv[1], sys.argv[2]
src = sqlite3.connect(src_path)
dst = sqlite3.connect(dst_path)
with dst:
    src.backup(dst)
dst.close(); src.close()
PY
  # 立刻校验备份可读且完整（坏备份等于没备份）
  "$PYTHON" - "$OUT" <<'PY'
import sqlite3, sys
c = sqlite3.connect(sys.argv[1])
ok = c.execute("pragma integrity_check").fetchone()[0]
c.close()
if ok != "ok":
    raise SystemExit("备份完整性校验失败: %s" % ok)
PY
  echo "[$(LOG_TS)] 已备份 $db → $(basename "$OUT") ($(stat -c%s "$OUT" 2>/dev/null || echo '?') B, integrity=ok)"
  gzip -f "$OUT"
  PRODUCED+=("$OUT.gz")

  if [[ -n "${BACKUP_GPG_RECIPIENT:-}" ]] && command -v gpg >/dev/null 2>&1; then
    gpg --yes --batch --encrypt --recipient "$BACKUP_GPG_RECIPIENT" "$OUT.gz"
    rm -f "$OUT.gz"          # 静态加密：不留明文
    echo "[$(LOG_TS)] 已加密 $db → $(basename "$OUT").gz.gpg（明文已删除）"
    PRODUCED[-1]="$OUT.gz.gpg"
  fi
done

# ── 配置备份（2026-11-17 审计补充）─────────────────────────────────────
# 之前只备 orders.db/users.db：/etc/hn-printer/config.py 里是微信 AppSecret、SECRET_KEY、
# 管理员 openid、S3 凭据 —— 丢了等于全站凭据没了；它不随代码发版、不在 git 里，而部署时
# 程序目录那份 config.py 只是 644 副本（删掉后凭据就只剩 /etc 一处）。两处都备，权限 600。
CONFIG_PRODUCED=()
for cfg in "/etc/hn-printer/config.py" "$PROJECT_DIR/config.py"; do
  [[ -f "$cfg" ]] || continue
  case "$cfg" in
    /etc/*) cfg_tag="etc_hn-printer_config" ;;
    *)      cfg_tag="dir_config" ;;
  esac
  OUT_CFG="$BACKUP_DIR/config_${cfg_tag}_${TS}.py.gz"
  gzip -c "$cfg" > "$OUT_CFG"
  chmod 600 "$OUT_CFG"
  echo "[$(LOG_TS)] 已备份配置 $cfg → $(basename "$OUT_CFG")（权限 600）"
  CONFIG_PRODUCED+=("$OUT_CFG")
done
if [[ ${#CONFIG_PRODUCED[@]} -eq 0 ]]; then
  echo "[$(LOG_TS)] [WARN] 没找到 config.py（/etc/hn-printer/ 与 $PROJECT_DIR 都没有）：凭据未被备份" >&2
fi

# 一个库都没备到 ⇒ 直接失败。绝不能"什么都没做却 exit 0"：
# 生产上首次跑就撞到过（PROJECT_DIR 指错 ⇒ 跳过两个库 ⇒ 恢复演练空跑还报 ok）。
if [[ ${#PRODUCED[@]} -eq 0 ]]; then
  echo "[$(LOG_TS)] 备份失败：在 $PROJECT_DIR 下没有找到任何数据库文件（orders.db/users.db/fonts/fonts.db）" >&2
  exit 3
fi

# 异地副本（可选）
if [[ -n "${BACKUP_REMOTE:-}" ]]; then
  for f in ${PRODUCED[@]+"${PRODUCED[@]}"}; do
    [[ -f "$f" ]] || continue
    if command -v scp >/dev/null 2>&1; then
      scp -q "$f" "$BACKUP_REMOTE" && echo "[$(LOG_TS)] 已异地复制 $(basename "$f") → $BACKUP_REMOTE"
    else
      echo "[$(LOG_TS)] [WARN] 未安装 scp，跳过异地复制" >&2
    fi
  done
fi

# 清理过期备份（orders_/users_/fonts_ 三类、明文与加密两种后缀都算；config_ 也一起清）
DELETED=$(find "$BACKUP_DIR" -maxdepth 1 -type f \
            \( -name 'orders_*.db.gz' -o -name 'orders_*.db.gz.gpg' \
               -o -name 'users_*.db.gz'  -o -name 'users_*.db.gz.gpg' \
               -o -name 'fonts_*.db.gz'  -o -name 'fonts_*.db.gz.gpg' \
               -o -name 'config_*.py.gz' \) \
            -mtime +"$RETENTION_DAYS" -print -delete | wc -l)
echo "[$(LOG_TS)] 清理超过 ${RETENTION_DAYS} 天的旧备份：$DELETED 个"

# 恢复演练：把备份恢复到一个空目录，核对完整性 + 行数 + 最新订单，再删掉临时目录
if [[ "${1:-}" == "--restore-check" ]]; then
  echo "[$(LOG_TS)] 恢复演练开始"
  RESTORE_DIR=$(mktemp -d)
  trap 'rm -rf "$RESTORE_DIR"' EXIT
  for f in ${PRODUCED[@]+"${PRODUCED[@]}"}; do
    [[ -f "$f" ]] || continue
    case "$f" in
      *.gpg)
        if command -v gpg >/dev/null 2>&1; then
          gpg --quiet --batch --decrypt "$f" > "$RESTORE_DIR/$(basename "${f%.gpg}")"
        else
          echo "[$(LOG_TS)] [WARN] 备份已加密但本机无 gpg，跳过恢复演练" >&2
        fi
        ;;
      *.gz)
        gzip -dc "$f" > "$RESTORE_DIR/$(basename "${f%.gz}")"
        ;;
      *) cp "$f" "$RESTORE_DIR/" ;;
    esac
  done
  # 配置备份也验一下能解开：坏包等于没备；只做 gzip -t，不把明文落进临时目录
  for f in ${CONFIG_PRODUCED[@]+"${CONFIG_PRODUCED[@]}"}; do
    [[ -f "$f" ]] || continue
    if gzip -t "$f"; then
      echo "[$(LOG_TS)] 配置备份可解压：$(basename "$f")"
    else
      echo "[$(LOG_TS)] [WARN] 配置备份损坏：$(basename "$f")" >&2
    fi
  done
  "$PYTHON" - "$RESTORE_DIR" "$PROJECT_DIR" <<'PY'
import os, sqlite3, sys
restore_dir, project_dir = sys.argv[1], sys.argv[2]
problems = []
DB_SPECS = (
    # (相对 PROJECT_DIR 的源库, 备份文件名前缀, 要核对行数的表)
    ("orders.db", "orders_", ("orders", "order_files", "files", "users")),
    ("users.db", "users_", ("users",)),
    (os.path.join("fonts", "fonts.db"), "fonts_", ("fonts", "font_wants", "font_want_devices")),
)
for name, prefix, tables in DB_SPECS:
    src_path = os.path.join(project_dir, name)
    if not os.path.exists(src_path):
        continue
    cands = [f for f in os.listdir(restore_dir) if f.startswith(prefix) and f.endswith(".db")]
    if not cands:
        problems.append(f"{name}: 恢复目录里没有对应的备份文件")
        continue
    rp = os.path.join(restore_dir, sorted(cands)[-1])
    src = sqlite3.connect(src_path)
    dst = sqlite3.connect(rp)
    if dst.execute("pragma integrity_check").fetchone()[0] != "ok":
        problems.append(f"{name}: 恢复后 integrity_check 失败")
    for table in tables:
        try:
            a = src.execute(f"select count(*) from {table}").fetchone()[0]
            b = dst.execute(f"select count(*) from {table}").fetchone()[0]
        except sqlite3.OperationalError:
            continue
        if a != b:
            problems.append(f"{name}.{table}: 行数不一致 src={a} bak={b}")
    if name == "orders.db":
        try:
            a = src.execute("select order_number from orders order by id desc limit 1").fetchone()
            b = dst.execute("select order_number from orders order by id desc limit 1").fetchone()
            if a != b:
                problems.append(f"orders: 最新订单不一致 src={a} bak={b}")
        except sqlite3.OperationalError:
            pass
        # WAL 安全性判据：备份里必须能看到源库**已提交**的全部订单（含还只在 -wal 里的）
        try:
            src_ids = {r[0] for r in src.execute("select id from orders").fetchall()}
            dst_ids = {r[0] for r in dst.execute("select id from orders").fetchall()}
            missing = src_ids - dst_ids
            if missing:
                problems.append(f"orders: 备份缺 {len(missing)} 行（WAL 未落盘？）")
        except sqlite3.OperationalError:
            pass
    src.close(); dst.close()
print("RESTORE_CHECK=" + ("ok" if not problems else "FAIL"))
for p in problems:
    print("  [RESTORE] " + p)
raise SystemExit(0 if not problems else 2)
PY
  echo "[$(LOG_TS)] 恢复演练结束"
fi

echo "[$(LOG_TS)] 备份完成，当前备份目录："
ls -lh "$BACKUP_DIR" | tail -20
