#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收 · 后端路由 + Socket.IO 事件快照（单文件巨石拆分 Phase 0）。

把 app.py 拆成 core/ services/ blueprints/ 之后，对外 HTTP 契约必须逐条一致：
  * URL 规则、HTTP methods、endpoint 名称（url_for 兼容）三条全部比对；
  * Socket.IO 已注册事件（按 namespace）比对。

基线：other/tests/fixtures/backend_route_snapshot.json
用法：
  python other/tests/verify_backend_route_snapshot.py            # 校验（exit 0 = 绿）
  python other/tests/verify_backend_route_snapshot.py --update   # 仅限有意的 API 变更时重建基线
"""
from __future__ import annotations

import io
import json
import os
import shutil
import sys
import tempfile
from pathlib import Path

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

ROOT = Path(__file__).resolve().parent.parent.parent
SRC = ROOT / "mobile_apps" / "printer-backend"
BASELINE = Path(__file__).resolve().parent / "fixtures" / "backend_route_snapshot.json"

# 只复制源码：不带本地私有配置与运行期数据（保证公共仓库 / 新机器可复现）。
_IGNORE = shutil.ignore_patterns(
    "__pycache__", "*.pyc", "config.py", "*.db", "*.db-*", "*.sqlite3",
    "uploads", "logs", "venv", ".venv", "backups", ".env",
)

ok_all = True


def check(name: str, cond: bool, detail: str = "") -> None:
    global ok_all
    if not cond:
        ok_all = False
    print("[%s] %s%s" % ("PASS" if cond else "FAIL", name,
                         ("  -- " + str(detail)) if detail and not cond else ""))


def _collect() -> dict:
    """在隔离副本里导入 app，收集路由与 Socket.IO 事件清单。"""
    tmp = tempfile.mkdtemp(prefix="hn_route_snapshot_")
    dst = os.path.join(tmp, "printer-backend")
    orig_cwd = os.getcwd()
    try:
        shutil.copytree(SRC, dst, ignore=_IGNORE)
        os.environ["FLASK_ENV"] = "development"
        os.environ["HN_NO_DEVICE_TOKEN_ROTATE"] = "1"
        sys.path.insert(0, dst)
        os.chdir(dst)
        import app as backend  # noqa: WPS433（故意延迟到临时副本就位后再导入）

        routes = sorted(
            [rule.rule, sorted(rule.methods or ()), rule.endpoint]
            for rule in backend.app.url_map.iter_rules()
        )
        server = getattr(backend.socketio, "server", None)
        handlers = getattr(server, "handlers", None)
        events = {}
        if isinstance(handlers, dict):
            for namespace, table in handlers.items():
                if isinstance(table, dict):
                    events[namespace] = sorted(table.keys())
        return {"routes": routes, "socketio_events": events}
    finally:
        os.chdir(orig_cwd)
        shutil.rmtree(tmp, ignore_errors=True)


def _route_key(route: list) -> tuple:
    return (route[0], tuple(route[1]))


def main() -> int:
    update = "--update" in sys.argv[1:]
    current = _collect()

    if update or not BASELINE.exists():
        BASELINE.parent.mkdir(parents=True, exist_ok=True)
        BASELINE.write_text(
            json.dumps(current, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
        )
        print("[INFO] 已写入基线 %s（routes=%d, namespaces=%d）" % (
            BASELINE.relative_to(ROOT), len(current["routes"]),
            len(current["socketio_events"])))
        if update:
            return 0

    baseline = json.loads(BASELINE.read_text(encoding="utf-8"))
    base_routes = {_route_key(r): r for r in baseline.get("routes", [])}
    cur_routes = {_route_key(r): r for r in current.get("routes", [])}

    missing = sorted(set(base_routes) - set(cur_routes))
    extra = sorted(set(cur_routes) - set(base_routes))
    endpoint_changed = []
    for key in sorted(set(base_routes) & set(cur_routes)):
        if base_routes[key][2] != cur_routes[key][2]:
            endpoint_changed.append((key, base_routes[key][2], cur_routes[key][2]))

    check("路由 URL+methods 集合与基线一致（基线 %d 条）" % len(base_routes),
          not missing and not extra,
          "缺失 %s；新增 %s" % (missing[:8], extra[:8]))
    check("路由 endpoint 名称与基线一致（url_for 兼容）", not endpoint_changed,
          str(endpoint_changed[:8]))

    base_events = baseline.get("socketio_events", {})
    cur_events = current.get("socketio_events", {})
    check("Socket.IO 已注册事件与基线一致（%s）" % (
        {ns: len(evs) for ns, evs in base_events.items()}),
        base_events == cur_events,
        "基线 %s；当前 %s" % (base_events, cur_events))

    print("\nSUMMARY: %s（routes=%d，socket namespaces=%d）" % (
        "PASS" if ok_all else "FAIL", len(cur_routes), len(cur_events)))
    return 0 if ok_all else 1


if __name__ == "__main__":
    sys.exit(main())
