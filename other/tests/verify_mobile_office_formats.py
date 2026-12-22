# -*- coding: utf-8 -*-
"""验收 · 移动端/后端对 .wps / .et / .rtf 的兼容（2026-12-15）

顾客从微信/手机选到 WPS 老格式与 RTF，云端链路要能收、能数页、能回报、能预览：
  · 后端白名单 + 魔数家族：wps/et = OLE，rtf = RTF 文本头；模板 .wpt/.dot/.ett/.xlt 仍不收；
  · 页数归属：wps/et/rtf 由本地打印工具转换后回报（服务端返回 0 待验证），
    与两端前端 PAGE_COUNT_LOCAL_EXTS 同一份清单（PRICE_PENDING_LOCAL_EXTS 同步）；
  · 服务端预览：_PREVIEW_OFFICE_EXTS 含 wps/et/rtf（LibreOffice 可渲染）；
  · 两端前端：supportedExts / SUPPORTED_EXTS、页数标签、needLocal 离线提示、文件图标；
  · 本地工具云端侧：页数分析分支、云端任务预转换条件、缩略图 OFFICE_EXTS 同步。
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
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
MP_INDEX = os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "index", "index.js")
MP_ME = os.path.join(REPO, "mobile_apps", "h_n_print", "pages", "me", "me.js")
MP_DETAIL = os.path.join(REPO, "mobile_apps", "h_n_print", "utils", "file_detail_card.js")
APP_PRINT = os.path.join(REPO, "mobile_apps", "android_app", "www", "print.js")
APP_ME = os.path.join(REPO, "mobile_apps", "android_app", "www", "me.js")
APP_HTML = os.path.join(REPO, "mobile_apps", "android_app", "www", "index.html")

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def _read(path):
    with open(path, encoding="utf-8") as f:
        return f.read()


TMP = tempfile.mkdtemp(prefix="hn_mobile_formats_")
DST = os.path.join(TMP, "printer-backend")
shutil.copytree(BACKEND, DST, ignore=shutil.ignore_patterns(
    "__pycache__", "config.py", "config.py.example",
    "orders.db", "users.db", "uploads", "logs", "*.db-wal", "*.db-shm"))
os.environ["FLASK_ENV"] = "development"
sys.path.insert(0, DST)
import app as backend  # noqa: E402

backend.init_db()

OLE = b"\xd0\xcf\x11\xe0\xa1\xb1\x1a\xe1" + b"\x00" * 64
RTF = b"{\\rtf1\\ansi test}"
PDF = b"%PDF-1.4\n%fake\n"
ZIP = b"PK\x03\x04" + b"\x00" * 32

print("=== 1. 后端上传白名单 + 魔数家族 ===")
for ext in ("wps", "et", "rtf"):
    check("whitelist contains %s" % ext, ext in backend.UPLOAD_EXT_WHITELIST)
for ext in ("wpt", "dot", "ett", "xlt"):
    check("template ext %s still rejected" % ext, ext not in backend.UPLOAD_EXT_WHITELIST)
check("wps OLE accepted", backend._check_upload_type("wps", OLE, "")[0] is True)
check("et OLE accepted", backend._check_upload_type("et", OLE, "")[0] is True)
check("rtf RTF accepted", backend._check_upload_type("rtf", RTF, "")[0] is True)
check("fake wps (PDF body) rejected", backend._check_upload_type("wps", PDF, "")[0] is False)
check("fake et (ZIP body) rejected", backend._check_upload_type("et", ZIP, "")[0] is False)
check("fake rtf (plain text) rejected", backend._check_upload_type("rtf", b"plain text", "")[0] is False)
check("rtf MIME family registered",
      backend._MIME_FAMILIES.get("application/rtf") == "rtf"
      and backend._MIME_FAMILIES.get("text/rtf") == "rtf")

print("\n=== 1b. 真实 /api/upload 行为（真 Flask + 真 SQLite）===")
OID = "openid-mobile-formats"
backend.ADMIN_OPENIDS.add(OID)
_orig_prewarm = backend._spawn_preview_prewarm
_orig_req = backend.request_page_analysis
backend._spawn_preview_prewarm = lambda *a, **k: None
backend.request_page_analysis = lambda *a, **k: True
try:
    _client = backend.app.test_client()
    _auth = {"Authorization": "Bearer " + backend.token_serializer.dumps(OID)}

    def _upload(name, data, mime=None):
        kw = {"data": {"file": (io.BytesIO(data), name, mime) if mime
                       else (io.BytesIO(data), name)},
              "headers": _auth, "content_type": "multipart/form-data"}
        return _client.post("/api/upload", **kw)

    for name, data in (("a.wps", OLE), ("b.et", OLE), ("c.rtf", RTF)):
        r = _upload(name, data)
        j = r.get_json() or {}
        check("upload %s -> 200 and page_count=0 (pending local analysis)" % name,
              r.status_code == 200 and j.get("page_count") == 0,
              "%s %s" % (r.status_code, j.get("message")))
    r = _upload("d.rtf", RTF, mime="application/msword")
    check("rtf with OS-guessed application/msword mime -> 200", r.status_code == 200,
          "%s %s" % (r.status_code, (r.get_json() or {}).get("message")))
    r = _upload("evil.wps", PDF)
    check("fake .wps (PDF body) -> 400", r.status_code == 400, r.status_code)
    r = _upload("evil.rtf", b"not an rtf")
    check("fake .rtf (plain text) -> 400", r.status_code == 400, r.status_code)
finally:
    backend._spawn_preview_prewarm = _orig_prewarm
    backend.request_page_analysis = _orig_req

print("\n=== 2. 页数待验证清单 + 服务端预览 ===")
for ext in ("wps", "et", "rtf"):
    check("get_file_page_count(None, %s) == 0" % ext,
          backend.get_file_page_count(None, ext) == 0)
    check("PRICE_PENDING_LOCAL_EXTS contains %s" % ext,
          ext in backend.PRICE_PENDING_LOCAL_EXTS)
    check("_PREVIEW_OFFICE_EXTS contains .%s" % ext,
          (".%s" % ext) in backend._PREVIEW_OFFICE_EXTS)
_pending = [
    {"file_name": "a.wps", "page_count": 1, "is_free": 0, "page_count_verified": 0},
    {"file_name": "b.et", "page_count": 1, "is_free": 0, "page_count_verified": 0},
    {"file_name": "c.rtf", "page_count": 1, "is_free": 0, "page_count_verified": 0},
]
check("unverified wps/et/rtf => price_pending",
      backend._order_price_pending(_pending) is True)
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
app_src = read_backend_tree_text()
for ext in ("wps", "et", "rtf"):
    check("pending SQL covers .%s" % ext, ("LIKE '%%.%s'" % ext) in app_src)

print("\n=== 3. 小程序 / Android 前端白名单与页数清单 ===")
mp = _read(MP_INDEX)
ap = _read(APP_PRINT)
for ext in (".wps", ".rtf", ".et"):
    check("mini supportedExts contains %s" % ext,
          ext in mp[mp.index("const supportedExts"):].split("]", 1)[0])
    check("app SUPPORTED_EXTS contains %s" % ext,
          ext in ap[ap.index("const SUPPORTED_EXTS"):].split("]", 1)[0])
check("mini PAGE_COUNT_LOCAL_EXTS == backend order",
      tuple(re.findall(r"'([^']+)'", re.search(
          r"const PAGE_COUNT_LOCAL_EXTS = \[([^\]]*)\]", mp).group(1)))
      == tuple(backend.PRICE_PENDING_LOCAL_EXTS))
check("app PAGE_COUNT_LOCAL_EXTS == backend order",
      tuple(re.findall(r"'([^']+)'", re.search(
          r"const PAGE_COUNT_LOCAL_EXTS = \[([^\]]*)\]", ap).group(1)))
      == tuple(backend.PRICE_PENDING_LOCAL_EXTS))
check("mini labels cover new exts",
      "wps: 'Word'" in mp and "rtf: 'Word'" in mp and "et: '" in mp)
check("app labels cover new exts",
      "wps: 'Word'" in ap and "rtf: 'Word'" in ap and "et: '" in ap)
check("mini needLocal covers new exts",
      "fext === 'wps'" in mp and "fext === 'et'" in mp and "fext === 'rtf'" in mp)
check("app needLocal covers new exts",
      "fext === 'wps'" in ap and "fext === 'et'" in ap and "fext === 'rtf'" in ap)
check("app file picker accept covers new exts",
      ".wps," in _read(APP_HTML) and ".et," in _read(APP_HTML) and ",.rtf," in _read(APP_HTML))
for label, p in (("mp me", MP_ME), ("mp detail", MP_DETAIL), ("app me", APP_ME)):
    s = _read(p)
    check("%s icons cover wps/rtf/et" % label,
          "'wps'" in s and "'rtf'" in s and "'et'" in s)
for label, p in (("mini", MP_INDEX), ("app", APP_PRINT)):
    s = _read(p)
    check("%s rejects template exts as unknown" % label,
          not any(e in s for e in ("'.wpt'", "'.dot'", "'.ett'", "'.xlt'")))

print("\n=== 4. 本地工具云端侧接线 ===")
cc_src = _read(os.path.join(LOCAL_TOOL, "cloud_client.py"))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gui_src = read_gui_tree_text().replace("_GUI.", "")
check("cloud_client analysis branch covers new exts",
      bool(re.search(r'if ext in \([^)]*"\.doc", "\.docx", "\.wps", "\.rtf", "\.xls", "\.xlsx", "\.et"',
                     cc_src, re.S)))
check("gui cloud pre-convert covers .wps/.rtf",
      gui_src.count('if ext in (".doc", ".docx", ".wps", ".rtf") and task.local_path') == 2
      and 'if ext in (".doc", ".docx", ".wps", ".rtf") and task.local_path and not cached_pdf:' in gui_src)
sys.path.insert(0, LOCAL_TOOL)
import cloud_thumb  # noqa: E402
check("cloud_thumb OFFICE_EXTS covers wps/et/rtf",
      {".wps", ".et", ".rtf"} <= cloud_thumb.OFFICE_EXTS)

print("\n" + ("=" * 60))
print("结果：" + ("全部通过" if ok_all else "存在失败项"))
sys.exit(0 if ok_all else 1)
