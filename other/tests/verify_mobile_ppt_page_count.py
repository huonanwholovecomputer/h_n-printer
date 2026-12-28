# -*- coding: utf-8 -*-
"""验收 · 移动端演示文稿（.ppt/.pptx）打印：页数口径与打印同源

背景（2026-12 用户需求：「类比 xlsx，本地打印工具和移动端都需要有 ppt 支持」）：
  打印侧：本地工具新增 ppt_printer（PowerPoint / WPS 演示原生导出，支持打印板式与讲义），
  云端顾客文件走 LibreOffice；移动端后端白名单早就收 ppt/pptx，缺的是**页数**：
  get_file_page_count 对 ppt/pptx 落到「默认 1 页」，多页幻灯片按 1 页少收费、
  页码区间校验永远按 1 页判；设备端页数分析分支也不认 ppt/pptx，落到 else 回报 1 页。

本脚本验收修复后的全链路（与 verify_mobile_excel_page_count.py 同一套路）：
  A. 静态接线：后端 8 处 + device 分析分支 + 两个前端（小程序 / APP）的扩展名清单；
  B. 行为（真 Flask + 真 SQLite）：pptx 页数未知 → 1 页兜底计价但 files 保持 0/0 →
     补推判据命中 → /api/file_page 惰性补推 → 回报后金额与父单页数一起重算；
  C. 变异自证：把 ppt/pptx 从 get_file_page_count 的待验证元组里删掉 ⇒ 判据必须变红。

用法：PYTHONPATH= PYTHONUTF8=1 <python> tests/verify_mobile_ppt_page_count.py  （exit 0 = 全绿）
"""
import io
import os
import re
import shutil
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SRC = os.path.join(REPO, "mobile_apps", "printer-backend")
MP_INDEX = os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.js")
MP_WXML = os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.wxml")
APP_PRINT = os.path.join(REPO, "mobile_apps", "android_app", "www", "print.js")
APP_INDEX = os.path.join(REPO, "mobile_apps", "android_app", "www", "index.html")
CLOUD_CLIENT = os.path.join(REPO, "local_print_tool", "cloud_client.py")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


TMP = tempfile.mkdtemp(prefix="hn_ppt_pages_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(SRC, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "config.py", "config.py.example",
    "orders.db", "users.db", "uploads", "logs", "*.db-wal", "*.db-shm"))
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
sys.path.insert(0, DST)

import app as backend  # noqa: E402

backend.init_db()

OID = "openid-ppt-pages"
backend.ADMIN_OPENIDS.add(OID)
HDR = {"Authorization": "Bearer " + backend.token_serializer.dumps(OID)}
client = backend.app.test_client()


def _read(path):
    with open(path, encoding="utf-8") as fh:
        return fh.read()


# ============================================================
# A. 静态接线
# ============================================================
print("=== A. 静态接线（后端 + 设备端 + 前端）===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
src = read_backend_tree_text()
cc = _read(CLOUD_CLIENT)
mp = _read(MP_INDEX)
wxml = _read(MP_WXML)
ap = _read(APP_PRINT)
ah = _read(APP_INDEX)

check("get_file_page_count 把 ppt/pptx 归入「等本地工具分析」",
      bool(re.search(r'if file_type in \([^)]*"ppt", "pptx"[^)]*\):', src, re.S)))
check("同函数对上述类型返回 0（待验证）而非 1",
      backend.get_file_page_count(None, "ppt") == 0
      and backend.get_file_page_count(None, "pptx") == 0)
check("上传成功后的补推条件含 ppt/pptx",
      bool(re.search(r'if page_count == 0 and ext_lower in \([^)]*"ppt", "pptx"[^)]*\)', src, re.S)))
check("/api/file_page 补推判据含 ppt/pptx",
      bool(re.search(r'_office_exts = \([^)]*"\.ppt", "\.pptx"[^)]*\)', src, re.S))
      and 'if (not row["page_count_verified"]' in src
      and "or ext in _office_exts" in src)
check("/api/file_page 服务端数页排除表含 ppt/pptx",
      bool(re.search(r'if ext and ext not in \([^)]*"\.ppt", "\.pptx"[^)]*\):', src, re.S)))
check("_pending_page_analysis_rows 的 SQL 覆盖 .ppt/.pptx",
      "LIKE '%.ppt'" in src and "LIKE '%.pptx'" in src)
check("_plan_order_files 的 verified 判定含 ppt/pptx",
      bool(re.search(r'page_count_verified = ext not in \([^)]*"ppt", "pptx"[^)]*\)', src, re.S)))
check("PRICE_PENDING_LOCAL_EXTS 含 ppt/pptx（临时价不可复制）",
      bool(re.search(r'PRICE_PENDING_LOCAL_EXTS = \([^)]*"ppt", "pptx"[^)]*\)', src, re.S)))
check("服务端 LibreOffice 数页的 Office 类型含 ppt/pptx",
      bool(re.search(r'_SERVER_PAGE_OFFICE_EXTS = \([^)]*"\.ppt", "\.pptx"[^)]*\)', src, re.S)))
check("设备端页数分析分支含 ppt/pptx（与打印同一引擎）",
      bool(re.search(r'if ext in \([^)]*"\.ppt", "\.pptx"[^)]*\):', cc, re.S)))
check("小程序 supportedExts 收 .ppt/.pptx",
      bool(re.search(r"const supportedExts = \[[^\]]*'\.ppt', '\.pptx'", mp, re.S)))
check("小程序 unsupportedExts 已剔除 .ppt/.pptx",
      bool(re.search(r"const unsupportedExts = \[[^\]]*\]", mp, re.S))
      and "ppt" not in re.search(r"const unsupportedExts = \[[^\]]*\]", mp, re.S).group(0))
check("小程序恢复路径的 excelWarning 清单已剔除 .ppt/.pptx",
      bool(re.search(r"excelWarning: \[[^\]]*'\.dwg', '\.dxf'[^\]]*\]\.indexOf\(ext\) !== -1", mp)))
check("APP SUPPORTED_EXTS 收 .ppt/.pptx",
      bool(re.search(r"const SUPPORTED_EXTS = \[[^\]]*'\.ppt', '\.pptx'", ap, re.S)))
check("APP UNSUPPORTED_EXTS 已剔除 .ppt/.pptx",
      bool(re.search(r"const UNSUPPORTED_EXTS = \[[^\]]*\]", ap, re.S))
      and "ppt" not in re.search(r"const UNSUPPORTED_EXTS = \[[^\]]*\]", ap, re.S).group(0))
check("小程序 PAGE_COUNT_LOCAL_EXTS 含 ppt/pptx（未 verified 不可信）",
      bool(re.search(r"const PAGE_COUNT_LOCAL_EXTS = \[[^\]]*'ppt', 'pptx'", mp, re.S)))
check("小程序 PAGE_COUNT_LOCAL_TYPE_LABELS 有 PPT 文案",
      "ppt: 'PPT', pptx: 'PPT'" in mp)
check("APP PAGE_COUNT_LOCAL_EXTS 含 ppt/pptx（未 verified 不可信）",
      bool(re.search(r"const PAGE_COUNT_LOCAL_EXTS = \[[^\]]*'ppt', 'pptx'", ap, re.S)))
check("APP PAGE_COUNT_LOCAL_TYPE_LABELS 有 PPT 文案",
      "ppt: 'PPT', pptx: 'PPT'" in ap)
check("小程序页数轮询的 needLocal 含 ppt/pptx",
      "fext === 'ppt' || fext === 'pptx'" in mp)
check("APP 页数轮询的 needLocal 含 ppt/pptx",
      "fext === 'ppt' || fext === 'pptx'" in ap)
check("前端文案不再把 PPT 列为不支持（小程序 wxml）",
      "PPT/CAD" not in wxml and "Excel/PPT" not in wxml)
check("前端文案不再把 PPT 列为不支持（APP index.html）",
      "PPT/CAD" not in ah and "Excel/PPT" not in ah)

# ============================================================
# B. 行为（真 Flask + 真 SQLite）
# ============================================================
print("\n=== B1. get_file_page_count：PPT 不再冒充 1 页 ===")
PPTX = os.path.abspath(os.path.join(backend.UPLOAD_DIR, "pptx", "mobile-ppt.pptx"))
os.makedirs(os.path.dirname(PPTX), exist_ok=True)
with open(PPTX, "wb") as fh:
    fh.write(b"PK-fake-pptx-fixture")
PDF = os.path.abspath(os.path.join(backend.UPLOAD_DIR, "pdf", "known-ppt.pdf"))
os.makedirs(os.path.dirname(PDF), exist_ok=True)
with open(PDF, "wb") as fh:
    fh.write(b"%PDF-1.4\n%%EOF\n")

check("磁盘上的 .pptx → 0（等待分析）", backend.get_file_page_count(PPTX, "pptx") == 0,
      str(backend.get_file_page_count(PPTX, "pptx")))
check("只给类型不带文件 → 0", backend.get_file_page_count(None, "ppt") == 0)
check("PDF 仍由服务端直接数页", backend.get_file_page_count(PDF, "pdf") >= 1)
check("图片仍按 1 页", backend.get_file_page_count(None, "jpg") == 1)


def _mk_file(fid, name, path, pages, verified, md5):
    with open(path, "wb") as fh:
        fh.write(b"fixture")
    conn = backend.get_db()
    conn.execute(
        """INSERT INTO files (id, original_name, saved_name, path, size, created_at,
                              page_count, page_count_verified, md5, openid)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
        (fid, name, name, path, os.path.getsize(path), "2026-12-21 21:00:00",
         pages, int(verified), md5, OID))
    conn.commit()
    conn.close()
    return fid


FID = _mk_file("ppt-unknown", "模拟电子技术复习.pptx", PPTX, 0, False, "md5-ppt-unknown")

print("\n=== B2. 页数未知的 PPT：只兜底计价，不写回 files ===")
r = client.post("/api/submit_order", headers=HDR,
                json={"files": [{"file_id": FID, "copies": 2, "duplex": "on"}],
                      "duplex": "on", "client": "wechat"})
j = r.get_json() or {}
check("提交成功", r.status_code == 200 and j.get("success"), f"{r.status_code} {j}")
sub = (j.get("files") or [{}])[0]
conn = backend.get_db()
frow = conn.execute("SELECT page_count, page_count_verified FROM files WHERE id = ?", (FID,)).fetchone()
ofrow = conn.execute("SELECT page_count, total_price FROM order_files ORDER BY id DESC LIMIT 1").fetchone()
orow = conn.execute("SELECT page_count FROM orders ORDER BY id DESC LIMIT 1").fetchone()
conn.close()
expect_per_copy = backend.calculate_price(1, "on", "")
check("响应按 1 页兜底计价", sub.get("page_count") == 1 and sub.get("page_count_verified") is False, str(sub))
check("order_files 按 1 页 × 2 份计价",
      ofrow["page_count"] == 1 and abs(ofrow["total_price"] - round(expect_per_copy * 2, 2)) < 1e-6,
      f"{dict(ofrow)} 期望单份 {expect_per_copy}")
check("★ files.page_count 保持 0（兜底值不写回）", frow["page_count"] == 0, str(dict(frow)))
check("★ files.page_count_verified 保持 0", int(frow["page_count_verified"]) == 0, str(dict(frow)))
check("父订单按兜底页数记账", orow["page_count"] == 2, str(dict(orow)))

print("\n=== B3. 补推判据 + /api/file_page 惰性补推 ===")
conn = backend.get_db()
pending = {row["id"] for row in backend._pending_page_analysis_rows(conn)}
conn.close()
check("页数未知的 .pptx 在待分析列表里", FID in pending, str(pending))

calls = []
_orig_req = backend.request_page_analysis


def _spy(file_id, file_name, prefer_client=""):
    calls.append((file_id, file_name))
    return True


backend.request_page_analysis = _spy
backend.is_printer_available = lambda: True
backend._has_online_convert_worker = lambda: True
try:
    calls.clear()
    body = (client.get(f"/api/file_page/{FID}", headers=HDR).get_json() or {})
    check("PPT 轮询触发补推分析", len(calls) == 1 and calls[0][0] == FID, str(calls))
    check("响应如实回 page_count=0 / verified=false",
          body.get("page_count") == 0 and body.get("verified") is False, str(body))
finally:
    backend.request_page_analysis = _orig_req
    backend.is_printer_available = lambda: len(backend.get_claiming_device_ids()) > 0
    backend._has_online_convert_worker = lambda: False

print("\n=== B4. 页数回报后：金额与父单页数一起重算 ===")
conn = backend.get_db()
conn.execute("UPDATE files SET page_count = 4, page_count_verified = 1 WHERE id = ?", (FID,))
conn.commit()
conn.close()
backend._recalc_prices_for_file(FID, 4)
conn = backend.get_db()
ofrow = conn.execute("SELECT page_count, total_price FROM order_files ORDER BY id DESC LIMIT 1").fetchone()
orow = conn.execute("SELECT page_count, total_price FROM orders ORDER BY id DESC LIMIT 1").fetchone()
conn.close()
expect4 = round(backend.calculate_price(4, "on", "") * 2, 2)
check("子任务页数/金额按 4 页重算",
      ofrow["page_count"] == 4 and abs(ofrow["total_price"] - expect4) < 1e-6, str(dict(ofrow)))
check("★ 父订单总价与页数同步（4×2=8）",
      abs(orow["total_price"] - expect4) < 1e-6 and orow["page_count"] == 8, str(dict(orow)))

print("\n=== B5. 临时价口径：未 verified 的 PPT 属于待定 ===")
check("_order_price_pending 对未 verified 的 pptx 判为待定",
      bool(backend._order_price_pending([
          {"file_name": "x.pptx", "page_count": 4, "page_count_verified": 0}])))
check("_order_price_pending 对已 verified 的 pptx 判为可信",
      not backend._order_price_pending([
          {"file_name": "x.pptx", "page_count": 4, "page_count_verified": 1}]))

# ============================================================
# C. 变异自证
# ============================================================
print("\n=== C. 变异自证（判据必须能红）===")
_pat = re.compile(r'if file_type in \([^)]*"ppt", "pptx"[^)]*\):', re.S)
mutated = re.sub(r'(if file_type in \([^)]*)"ppt", "pptx"', r'\1', src, count=1, flags=re.S)
_m_before = bool(_pat.search(src))
_m_after = bool(_pat.search(mutated))
check("改动前判据为真", _m_before)
check("把 ppt/pptx 从待验证元组删掉后判据变红", _m_before and not _m_after)

print("\n" + ("=" * 60))
print("移动端 PPT 页数 · 验收: " + ("全部通过 ✅" if ok_all else "存在失败 ❌"))
sys.exit(0 if ok_all else 1)
