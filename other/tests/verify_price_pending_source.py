# -*- coding: utf-8 -*-
"""验收 · 订单详情「合计价格 待定」的判据：只该对"页数可能被兜底"的文件生效（2026-12-08）

现场（HN20261208-0039，用户截图）：一张 jpg，详情页明明写着「1 页 / 1 份 / 1 张 / 单面」，
出纸 1 张、金额 ¥0.30 早就是确定值，可「合计价格」一直显示「待定」。

根因：`_order_price_pending()` 旧口径是「order_files.page_count_verified=0 ⇒ 待定」。
但 verified 的语义是"**经本地打印工具回报**"，而
  · 图片：上传时服务端直接按 1 页（`get_file_page_count`），页数是**确定值**；
  · PDF：上传时服务端 pypdf 直接数页，也是确定值；
  · 只有 doc/docx/md/txt/csv/xls/xlsx 服务端数不了，才是"提交时按 1 页兜底"的临时价。
图片/PDF 的 verified 永远 0（分析链路只推 Word/表格，见 `_pending_page_analysis_rows`），
于是只要不是本地工具 GUI 打的单（例如走常驻站点 station_api 的 print_success，它只写
status/stage、不动 page_count_verified），金额就永久被藏起来。

修法：待定判据改成「页数缺失/为 0」或「类型属于 PRICE_PENDING_LOCAL_EXTS 且未验证」，
与两端前端的 `PAGE_COUNT_LOCAL_EXTS`（index.js / print.js 的复制价格拦截）同一份清单。

本脚本用真实 Flask + 真实 SQLite（复制一份后端到临时目录）验收：
  A. 单张 jpg（verified=0）→ price_pending=false，且金额照实下发 ¥0.30（现场那条）
  B. 多页 PDF（verified=0）→ 不待定（服务端数得出页数）
  C. 多页 docx 已验证（verified=1）→ 不待定
  D. docx 未验证（verified=0）→ 仍待定（2026-11-23 用户口径：不许展示临时价）
  E. md/txt/csv 未验证 → 仍待定
  F. page_count=0 → 待定
  G. 免费单（is_free=1）不参与判定
  H. 历史行没有 page_count_verified（None）→ 视为已可信
  I. 认不出扩展名的行（verified=0）→ 保守待定
  J. 静态同源：后端清单 == 两端前端 PAGE_COUNT_LOCAL_EXTS（改一处必须同步三处）

用法: PYTHONPATH= PYTHONUTF8=1 <python> other/tests/verify_price_pending_source.py  （exit 0 = 全绿）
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
BACKEND = os.path.join(REPO, "mobile_apps", "printer-backend")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


TMP = tempfile.mkdtemp(prefix="hn_pricepending_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(BACKEND, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "config.py", "config.py.example",
    "orders.db", "users.db", "uploads", "logs", "*.db-wal", "*.db-shm"))
os.chdir(DST)
os.environ["FLASK_ENV"] = "development"
sys.path.insert(0, DST)
import app as backend  # noqa: E402

backend.init_db()
OID = "openid-price-pending"
backend.ADMIN_OPENIDS.add(OID)
HDR = {"Authorization": "Bearer " + backend.token_serializer.dumps(OID)}
client = backend.app.test_client()


def _mk_order(order_no, files, total_price):
    """files: [(file_name, page_count, verified, is_free)]；返回 order id。"""
    conn = backend.get_db()
    cur = conn.execute(
        "INSERT INTO orders (file, copies, status, created_at, openid, duplex, page_count,"
        " total_price, order_number, source, is_admin_print)"
        " VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
        (files[0][0], 1, "sent", "2026-12-08 21:03:14", OID, "on",
         files[0][1], total_price, order_no, "app", 0))
    oid = cur.lastrowid
    for (fn, pc, verified, free) in files:
        conn.execute(
            "INSERT INTO order_files (order_id, file_name, copies, page_count, total_price,"
            " status, created_at, duplex, is_free, page_count_verified)"
            " VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
            (oid, fn, 1, pc, total_price, "sent", "2026-12-08 21:03:14",
             "off" if pc <= 1 else "on", int(free), int(verified)))
    conn.commit()
    conn.close()
    return oid


def _detail(oid):
    """GET /api/order/<id> → 订单字典（响应形如 {success, order:{...}}）"""
    r = client.get("/api/order/%d" % oid, headers=HDR)
    j = r.get_json() or {}
    return r.status_code, (j.get("order") or {})


print("=== A. 单张 jpg（服务端数页确定，verified=0）→ 不该待定，金额照实下发 ===")
oid_img = _mk_order("HN20261208-9001", [("Screenshot_20261207_220733.jpg", 1, 0, 0)], 0.30)
rc, j = _detail(oid_img)
check("详情接口 200", rc == 200, "rc=%s" % rc)
check("★ 单张 jpg 不再显示「待定」（price_pending=false）",
      j.get("price_pending") is False, "price_pending=%r" % (j.get("price_pending"),))
check("金额照实下发 0.30", abs(float(j.get("total_price") or 0) - 0.30) < 1e-9,
      "total_price=%r" % (j.get("total_price"),))
check("页数/张数仍按 1 页 1 张", j.get("total_pages") == 1 and j.get("total_sheets") == 1,
      "pages=%r sheets=%r" % (j.get("total_pages"), j.get("total_sheets")))

print("\n=== B~G. 各类文件的待定判据（真实 /api/order/<id> 下发值）===")
CASES = [
    # (说明, 文件名, page_count, verified, is_free, 期望 price_pending)
    ("多页 PDF 未验证（服务端 pypdf 数得出）", "静电场(大物B).pdf", 5, 0, 0, False),
    ("docx 已验证 7 页", "作业.docx", 7, 1, 0, False),
    ("docx 未验证（提交时按 1 页兜底）", "作业.docx", 1, 0, 0, True),
    ("md 未验证（服务端只按 1 页兜底）", "说明.md", 1, 0, 0, True),
    ("txt 未验证", "笔记.txt", 1, 0, 0, True),
    ("csv 未验证", "数据.csv", 1, 0, 0, True),
    ("xlsx 未验证", "表.xlsx", 3, 0, 0, True),
    ("page_count=0（页数根本没数出来）", "作业.docx", 0, 0, 0, True),
    ("免费单不参与判定（jan. is_free=1）", "作业.docx", 1, 0, 1, False),
]
for (label, fn, pc, ver, free, expect) in CASES:
    oid = _mk_order("HN20261209-%04d" % (CASES.index((label, fn, pc, ver, free, expect)) + 1),
                    [(fn, pc, ver, free)], 0.30)
    rc, j = _detail(oid)
    check("%s → price_pending=%s" % (label, expect),
          rc == 200 and j.get("price_pending") is expect,
          "rc=%s price_pending=%r" % (rc, j.get("price_pending")))

print("\n=== H~I. 函数直判：历史行（无 verified 列）/ 认不出扩展名 ===")
f_legacy = [{"file_name": "旧单.docx", "page_count": 1, "is_free": 0}]   # 没有 page_count_verified
check("历史行没有 page_count_verified → 视为已可信（保持旧兼容口径）",
      backend._order_price_pending(f_legacy) is False)
check("认不出扩展名 + 未验证 → 保守待定",
      backend._order_price_pending([{"file_name": "无后缀文件", "page_count": 1,
                                     "is_free": 0, "page_count_verified": 0}]) is True)
check("无 file_name 的历史降级行 + 未验证 → 保守待定",
      backend._order_price_pending([{"page_count": 1, "is_free": 0,
                                     "page_count_verified": 0}]) is True)
check("空列表 → 不待定", backend._order_price_pending([]) is False)
check("None → 不待定", backend._order_price_pending(None) is False)

print("\n=== J. 静态同源：后端清单 == 两端前端 PAGE_COUNT_LOCAL_EXTS ===")
MP_INDEX = os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.js")
ANDROID_PRINT = os.path.join(REPO, "mobile_apps", "android_app", "www", "print.js")


def _front_list(path):
    src = io.open(path, encoding="utf-8").read()
    m = re.search(r"PAGE_COUNT_LOCAL_EXTS\s*=\s*\[([^\]]*)\]", src)
    if not m:
        return None
    return tuple(re.findall(r"'([^']+)'", m.group(1)))


mp_list = _front_list(MP_INDEX)
and_list = _front_list(ANDROID_PRINT)
check("小程序 index.js 有 PAGE_COUNT_LOCAL_EXTS", bool(mp_list), repr(mp_list))
check("APP print.js 有 PAGE_COUNT_LOCAL_EXTS", bool(and_list), repr(and_list))
check("★ 后端 PRICE_PENDING_LOCAL_EXTS == 小程序清单（改一处必须同步）",
      tuple(backend.PRICE_PENDING_LOCAL_EXTS) == mp_list,
      "后端=%r 小程序=%r" % (tuple(backend.PRICE_PENDING_LOCAL_EXTS), mp_list))
check("★ 后端 PRICE_PENDING_LOCAL_EXTS == APP 清单",
      tuple(backend.PRICE_PENDING_LOCAL_EXTS) == and_list,
      "后端=%r APP=%r" % (tuple(backend.PRICE_PENDING_LOCAL_EXTS), and_list))

print()
if ok_all:
    print("全部通过")
    sys.exit(0)
print("存在失败项")
sys.exit(1)
