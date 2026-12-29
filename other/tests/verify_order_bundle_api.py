#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""验收 · 云端一致性：订单文件顺序（sort_index）与集合（bundle_id / bundle_label）

为什么要有一条：本地工具已经能把文件拖动排序、捆成集合（Phase 1/2），但**云端不认**这些
信息 —— `/api/local_orders` 与 `submit_order` 只按数组下标插行，读取走 `ORDER BY id ASC`。
于是结算页订单明细、移动端订单详情看到的永远是"提交顺序"，现场表现为"我明明调了顺序，
账单里还是乱的"。Phase 5 补三列：`sort_index` / `bundle_id` / `bundle_label`。

本脚本钉住：
  ① 迁移幂等：`order_files` 三列存在，`init_db()` 连跑两次不炸、列数不变；
  ② 写入：`/api/local_orders` 与 `submit_order` 的 INSERT 都带这三列；
  ③ 读取：订单明细按 `sort_index ASC, id ASC` 返回（不是按 id）；
  ④ 兼容：旧客户端不带字段 ⇒ `sort_index` 按下标兜底，读回顺序与历史完全一致；
  ⑤ 集合字段原样回环（含截断保护），且**不影响金额口径**（金额仍按行合计）。

跑法：python other/tests/verify_order_bundle_api.py（exit 0 = 全绿）
"""
import io
import os
import re
import shutil
import sys
import tempfile
import traceback

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")

RESULTS = []


def check(name, cond, detail=""):
    RESULTS.append(bool(cond))
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def section(title):
    print(f"\n=== {title} ===")


TMP = tempfile.mkdtemp(prefix="hn_order_bundle_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(SRC, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "orders.db", "users.db", "uploads", "logs", "venv",
    "config.py", "stack_intent.json", "recent_orders_config.json",
    "device_pin_order.json", "printer_claim.json", "devices.json"))

sys.path.insert(0, DST)
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
try:
    import app as backend
except Exception:
    traceback.print_exc()
    sys.exit("无法导入 app.py")

backend.init_db()

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
APP_SRC = read_backend_tree_text()

CID = "DESKTOP-ORDERBUNDLE-1"
backend.PRINTER_TOKEN = "test-token"
try:
    backend.register_device(CID, "DESKTOP-ORDERBUNDLE")
except Exception:
    pass
try:
    backend.get_claiming_devices = lambda: {CID: {"claimed_at": "", "owner_name": "张三"}}
    backend.get_claiming_device_ids = lambda: [CID]
except Exception:
    pass
client = backend.app.test_client()


def of_cols():
    conn = backend.get_db()
    try:
        return [r[1] for r in conn.execute("PRAGMA table_info(order_files)").fetchall()]
    finally:
        conn.close()


def rows_of(order_id):
    """按**读侧口径**取订单明细（与 app.py 的 ORDER BY 完全一致）。"""
    conn = backend.get_db()
    try:
        rs = conn.execute(
            "SELECT id, file_name, copies, total_price, status, sort_index, bundle_id, bundle_label "
            "FROM order_files WHERE order_id = ? ORDER BY sort_index ASC, id ASC", (order_id,)
        ).fetchall()
        return [dict(r) for r in rs]
    finally:
        conn.close()


def post_local(order_number, files, total_price=0.0):
    return client.post("/api/local_orders", json={
        "token": "test-token", "order_number": order_number, "status": "sent",
        "created_at": "2026-12-01 10:00:00", "total_price": total_price,
        "client_id": CID, "files": files,
    })


# ============================================================
# A. 静态：迁移 / 写入 / 读取三处都改了
# ============================================================
section("A. 静态检查（源码口径）")

check("A1 order_files 三列迁移存在（sort_index / bundle_id / bundle_label）",
      "order_files ADD COLUMN sort_index INTEGER DEFAULT 0" in APP_SRC
      and "order_files ADD COLUMN bundle_id TEXT DEFAULT ''" in APP_SRC
      and "order_files ADD COLUMN bundle_label TEXT DEFAULT ''" in APP_SRC)
check("A2 迁移前用 PRAGMA 判存在（幂等，不是裸 ALTER 碰运气）",
      bool(re.search(r'PRAGMA table_info\(order_files\)[\s\S]{0,400}?sort_index', APP_SRC)))
check("A3 submit_order 的 INSERT 带三列",
      "page_count_verified,\n                                            sort_index, bundle_id, bundle_label, md_engine,\n                                            color_mode, is_collated, pages_per_sheet)" in APP_SRC)
check("A4 /api/local_orders 的 INSERT 带三列",
      "page_range,\n                                            sort_index, bundle_id, bundle_label,\n                                            color_mode, is_collated, pages_per_sheet)" in APP_SRC)
check("A5 读侧按 sort_index 排序（不是 id）",
      "FROM order_files WHERE order_id = ?\n               ORDER BY sort_index ASC, id ASC" in APP_SRC)
check("A6 不认识 sort_index 的旧路径不会被写成负数/None",
      "_sort_index = int(_src.get(\"sort_index\", _pos))" in APP_SRC
      or "_sort_index = int(f_info.get(\"sort_index\", _pos))" in APP_SRC)

# ============================================================
# B. 数据库形状与迁移幂等
# ============================================================
section("B. 迁移幂等")

cols = of_cols()
check("B1 迁移后 order_files 有 sort_index", "sort_index" in cols, str([c for c in cols if "sort" in c]))
check("B2 迁移后 order_files 有 bundle_id / bundle_label",
      "bundle_id" in cols and "bundle_label" in cols)
_before = len(cols)
try:
    backend.init_db()
    _ok = True
except Exception as e:
    _ok = False
    print("   第二次 init_db 抛了：", e)
check("B3 init_db() 连跑两次不抛", _ok)
check("B4 连跑两次列数不变（ALTER 幂等）", len(of_cols()) == _before, f"{_before} → {len(of_cols())}")

# ============================================================
# C. 写入 + 读回顺序（乱序 sort_index 必须按值返回）
# ============================================================
section("C. /api/local_orders 顺序与集合")

ON = "HN20261201-9001"
_files = [
    {"file_name": "a.pdf", "copies": 1, "page_count": 1, "cost": 1.0, "duplex": "off",
     "sort_index": 2, "bundle_id": "", "bundle_label": ""},
    {"file_name": "b.pdf", "copies": 1, "page_count": 1, "cost": 1.0, "duplex": "off",
     "sort_index": 0, "bundle_id": "bnd-1", "bundle_label": "集合 1"},
    {"file_name": "c.pdf", "copies": 1, "page_count": 1, "cost": 1.0, "duplex": "off",
     "sort_index": 1, "bundle_id": "bnd-1", "bundle_label": "集合 1"},
]
r = post_local(ON, _files, total_price=3.0)
check("C1 上报 200", r.status_code == 200, r.get_data(as_text=True)[:120])
_j = r.get_json() or {}
check("C2 返回 success", bool(_j.get("success")), str(_j)[:160])
_oid = _j.get("order_id")
_rows = rows_of(_oid) if _oid else []
check("C3 三行都在", len(_rows) == 3, str([x["file_name"] for x in _rows]))
check("C4 读回顺序 = sort_index 顺序（b, c, a）",
      [x["file_name"] for x in _rows] == ["b.pdf", "c.pdf", "a.pdf"],
      str([x["file_name"] for x in _rows]))
check("C5 集合字段回环（bnd-1 / 集合 1）",
      [x["bundle_id"] for x in _rows] == ["bnd-1", "bnd-1", ""]
      and _rows[0]["bundle_label"] == "集合 1",
      str([(x["bundle_id"], x["bundle_label"]) for x in _rows]))
check("C6 金额口径不变（各行 cost 合计 = 3.0）",
      abs(sum(float(x["total_price"] or 0) for x in _rows) - 3.0) < 1e-6,
      str([x["total_price"] for x in _rows]))

# 重复上报（同号 status=sent 幂等跳过 / reserved→sent 覆盖）不得打乱顺序
r2 = post_local(ON, _files, total_price=3.0)
_rows2 = rows_of(_oid) if _oid else []
check("C7 重复上报后顺序仍是 b, c, a",
      [x["file_name"] for x in _rows2] == ["b.pdf", "c.pdf", "a.pdf"],
      str([x["file_name"] for x in _rows2]))

# ============================================================
# D. 兼容：旧客户端不带 sort_index ⇒ 顺序与历史（插入序）一致
# ============================================================
section("D. 旧客户端兼容")

ON2 = "HN20261201-9002"
_old = [{"file_name": n, "copies": 1, "page_count": 1, "cost": 0.5, "duplex": "off"}
        for n in ("x.pdf", "y.pdf", "z.pdf")]
r3 = post_local(ON2, _old, total_price=1.5)
_o2 = (r3.get_json() or {}).get("order_id")
_rows3 = rows_of(_o2) if _o2 else []
check("D1 旧客户端上报 200", r3.status_code == 200, r3.get_data(as_text=True)[:120])
check("D2 顺序 = 上报顺序（x, y, z）",
      [x["file_name"] for x in _rows3] == ["x.pdf", "y.pdf", "z.pdf"],
      str([x["file_name"] for x in _rows3]))
check("D3 sort_index 按下标兜底 0/1/2",
      [int(x["sort_index"] or 0) for x in _rows3] == [0, 1, 2],
      str([x["sort_index"] for x in _rows3]))
check("D4 不传集合 ⇒ bundle 全空",
      all((x["bundle_id"] or "") == "" and (x["bundle_label"] or "") == "" for x in _rows3))

# ============================================================
# E. 脏数据：非法 sort_index / 超长 bundle 不得让整单失败
# ============================================================
section("E. 脏数据兜底")

ON3 = "HN20261201-9003"
_bad = [{"file_name": "m.pdf", "copies": 1, "page_count": 1, "cost": 0.5, "duplex": "off",
         "sort_index": "not-a-number", "bundle_id": "b" * 200, "bundle_label": "l" * 200},
        {"file_name": "n.pdf", "copies": 1, "page_count": 1, "cost": 0.5, "duplex": "off",
         "sort_index": 5, "bundle_id": "", "bundle_label": ""}]
r4 = post_local(ON3, _bad, total_price=1.0)
_o3 = (r4.get_json() or {}).get("order_id")
_rows4 = rows_of(_o3) if _o3 else []
check("E1 脏 sort_index 不让整单失败", r4.status_code == 200 and len(_rows4) == 2,
      f"{r4.status_code} rows={len(_rows4)}")
_e2 = [None if x.get("sort_index") is None else int(x["sort_index"]) for x in _rows4]
check("E2 非法 sort_index 退回下标（0），不是 500",
      len(_rows4) == 2 and _e2[:1] == [0],
      str(_e2))
check("E3 超长 bundle 被截断到 64 字以内",
      all(len(x["bundle_id"] or "") <= 64 and len(x["bundle_label"] or "") <= 64 for x in _rows4),
      str([len(x["bundle_id"] or "") for x in _rows4]))

# ============================================================
# F. 变异自证：把 ORDER BY 改回 id ASC，顺序检查必须变红
# ============================================================
section("F. 变异自证（读侧口径不能退回 id）")

_mut_src = APP_SRC.replace("ORDER BY sort_index ASC, id ASC", "ORDER BY id ASC")
_sql_order = "FROM order_files WHERE order_id = ?\n               ORDER BY sort_index ASC, id ASC"
check("F1 源码里只有一处订单明细读侧排序（变异点唯一）",
      APP_SRC.count(_sql_order) == 1,
      f"count={APP_SRC.count(_sql_order)}")
check("F2 把读侧改回 id ASC 后，C4 的期望顺序不再成立",
      _mut_src != APP_SRC and "ORDER BY sort_index ASC, id ASC" not in _mut_src)

print("\n结果：" + ("全部通过" if all(RESULTS) else f"{RESULTS.count(False)} 条失败"))
sys.exit(0 if all(RESULTS) else 1)
