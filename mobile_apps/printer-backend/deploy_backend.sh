#!/usr/bin/env bash
# ============================================================
# 后端部署脚本（S1-10：部署链的**唯一入口**，别再手写 tar 命令）
#
# 为什么要有这个文件：`更新后端服务.txt` 里原来是一条手写 tar 管道，排除项靠人记。
# 一次漏 `--exclude=config.py` 就把开发机的微信 AppSecret / SECRET_KEY / printer token
# 覆盖到生产（DS-10 / DS-18）。排除项写进脚本 + 有验收脚本盯着，才不会靠"记得"。
#
# 用法：
#   bash deploy_backend.sh --dry-run    # 只打印将要上传的文件清单（不连服务器）
#   bash deploy_backend.sh              # 打包 + 上传 + 重启（需要 SSH 免密/密钥）
#   SSH_TARGET=root@1.2.3.4 bash deploy_backend.sh   # 覆盖目标机
#   DEPLOY_OVERLAY_DIR=<私有目录> bash deploy_backend.sh   # 先回填生产值（见下）
#
# 生产脱敏回填（与 other/ops/deploy_backend.ps1 同一口径，B1 拆包后占位符已从 app.py
# 移到 core/db.py）：公开仓库里的 core/db.py 有 4 处带运行时语义的占位符
# （历史管理员 / 历史打印机名称）。真部署若 staging 仍含这些占位符会 fail-closed；
# 用 DEPLOY_OVERLAY_DIR 指向本地私有目录（与 printer-backend 同相对结构，如 core/db.py），
# 只允许覆盖 staging 中已存在的白名单文件。--dry-run 只告警不拦；救援可显式 ALLOW_REDACTED=1。
#
# 排除项（**不要删任何一条**）：
#   config.py / config.py.example  配置由服务器侧维护（/etc/hn-printer/config.py，600）
#   *.bak* / *.db / uploads / logs 运行时数据与备份（含 token、用户文件、订单）
#   devices.json / printer_claim.json / order_counter.json  运行时状态
#   __pycache__ / venv / *.pyc     构建垃圾
# ============================================================
set -euo pipefail
cd "$(dirname "$0")"

SSH_TARGET="${SSH_TARGET:-}"
# 额外 ssh 参数（如 -i /path/to/key），空格分隔
SSH_OPTS="${SSH_OPTS:-}"
REMOTE_DIR="${REMOTE_DIR:-/home/printer-backend}"
SERVICE="${SERVICE:-printer-backend}"

EXCLUDES=(
  --exclude='./config.py'
  --exclude='./config.py.example'
  --exclude='./*.bak'
  --exclude='./*.bak-*'
  --exclude='./*.bak.*'
  --exclude='./orders.db'
  --exclude='./orders.db-wal'
  --exclude='./orders.db-shm'
  --exclude='./users.db'
  --exclude='./users.db-wal'
  --exclude='./users.db-shm'
  --exclude='./uploads'
  --exclude='./logs'
  --exclude='./devices.json'
  --exclude='./device_secrets.json'
  --exclude='./printer_claim.json'
  --exclude='./order_counter.json'
  --exclude='./__pycache__'
  --exclude='./venv'
  --exclude='./*.pyc'
  --exclude='./_sec-baseline-*'
  --exclude='./_deploy-*'
  --exclude='./_s110-*'
  --exclude='./.git'
)

# ── staging：先按排除项复制到临时目录，再做 overlay + 占位符闸门，最后才打包 ──
WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/hn-backend-deploy.XXXXXX")"
trap 'rm -rf "$WORK_DIR"' EXIT
STAGE="$WORK_DIR/stage"
mkdir -p "$STAGE"
tar cf - "${EXCLUDES[@]}" . | tar xf - -C "$STAGE"

if [[ -n "${DEPLOY_OVERLAY_DIR:-}" ]]; then
  if [[ ! -d "$DEPLOY_OVERLAY_DIR" ]]; then
    echo "DEPLOY_OVERLAY_DIR 不存在：$DEPLOY_OVERLAY_DIR" >&2
    exit 2
  fi
  while IFS= read -r -d '' rel; do
    rel="${rel#./}"
    if [[ ! -f "$STAGE/$rel" ]]; then
      echo "overlay 文件不在可部署白名单内：$rel" >&2
      exit 2
    fi
    cp -f "$DEPLOY_OVERLAY_DIR/$rel" "$STAGE/$rel"
  done < <(cd "$DEPLOY_OVERLAY_DIR" && find . -type f -print0)
fi

# 只扫 core/db.py 的代码行（整行注释跳过）；与 PowerShell 脚本的闸门同一目标文件与口径。
PLACEHOLDER_HITS=""
if [[ -f "$STAGE/core/db.py" ]]; then
  PLACEHOLDER_HITS="$(grep -nE "(UPDATE orders SET owner_name = '成员A'|LEGACY_PRINTER_CLIENT[[:space:]]*=[[:space:]]*\"DESKTOP-REDACTED|entry\\[\"device_name\"\\].*DESKTOP-REDACTED|entry\\[\"owner_name\"\\].*成员B)" "$STAGE/core/db.py" | grep -vE '^[0-9]+:[[:space:]]*#' || true)"
fi
if [[ -n "$PLACEHOLDER_HITS" ]]; then
  _msg="staging 的 core/db.py 仍含公开仓库脱敏占位符（历史管理员/历史打印机）。请用 DEPLOY_OVERLAY_DIR 传入生产值回填后的 core/db.py（见 docs/部署与发版.md）。命中行：$(printf '%s' "$PLACEHOLDER_HITS" | cut -d: -f1 | paste -sd, -)"
  if [[ "${1:-}" == "--dry-run" ]]; then
    echo "[WARN] $_msg" >&2
  elif [[ "${ALLOW_REDACTED:-}" == "1" ]]; then
    echo "[WARN] $_msg —— 已显式 ALLOW_REDACTED=1，继续。" >&2
  else
    echo "❌ $_msg" >&2
    exit 3
  fi
fi

if [[ "${1:-}" == "--dry-run" ]]; then
  echo "# 将要上传的文件清单（排除项、overlay 与占位符闸门已生效）"
  tar czf - -C "$STAGE" . | tar tzf - | sort
  exit 0
fi

# --dry-run 不需要目标（离线核对排除项）；只有真部署才要求 SSH_TARGET。
# 2026-12-05：脱敏删掉默认目标后，若把校验放在 --dry-run 前面，
# 离线验收 verify_deploy_excludes.py 会直接 exit 2 变红。
if [ -z "$SSH_TARGET" ]; then
  echo "请先设置 SSH_TARGET（例如 SSH_TARGET=root@your-host bash deploy_backend.sh）" >&2
  exit 2
fi

echo "==> 打包上传到 $SSH_TARGET:$REMOTE_DIR"
tar czf - -C "$STAGE" . \
  | ssh $SSH_OPTS "$SSH_TARGET" "cd $REMOTE_DIR && tar xzf -"

# ── 行尾归一化（2026-10-24 实测补上，别删）─────────────────────────────
# Windows 工作区是 core.autocrlf=true + 各种编辑器混排：**同一个目录里既有 LF 也有
# CRLF 文件**（2026-10-24 实测：app.py 是 CRLF、gunicorn_config.py/requirements.txt 是 LF）。
# 直接 tar 会把 CRLF 带上线 ⇒ 线上文件与 `git show <rev>:path` 的 blob **字节不同**，
# 而"线上 LF-md5 == 某个 commit 的 blob"正是判断『线上有没有仓库外手改』的唯一口径
# （覆盖前必须先核，见部署前检查清单）。带上 CRLF 会让下一次部署误判成"有手工热修"。
# Python 对 CRLF 无感，所以这个偏差**不会**以运行错误的形式暴露，只能靠这里兜住。
echo "==> 归一化行尾（CRLF → LF）"
ssh $SSH_OPTS "$SSH_TARGET" "REMOTE_DIR='$REMOTE_DIR' SERVICE='$SERVICE' bash -s" <<'REMOTE_EOF'
set -euo pipefail
cd "$REMOTE_DIR"
fixed=0
while IFS= read -r -d '' f; do
  if grep -qU $'\r' "$f" 2>/dev/null; then
    sed -i 's/\r$//' "$f"; echo "    LF <- $f"; fixed=$((fixed + 1))
  fi
done < <(find . -maxdepth 2 -type f \
  \( -name '*.py' -o -name '*.sh' -o -name '*.md' -o -name '*.txt' -o -name '*.json' \
     -o -name '*.conf' -o -name '*.service' -o -name '*.yml' \) \
  -not -path './venv/*' -not -path './uploads/*' -not -path './logs/*' -not -path './static/*' \
  -not -path './_sec-*' -not -path './_deploy-*' -not -path './_s110-*' \
  -not -path './local_print_tool/*' -print0)
echo "    归一化 $fixed 个文件"
systemctl restart "$SERVICE"
echo "==> 重启完成，等待 6 秒后冒烟"
sleep 6
systemctl is-active "$SERVICE"
curl -sS -o /dev/null -w 'ping=%{http_code}\n' http://127.0.0.1:5000/api/ping
REMOTE_EOF
