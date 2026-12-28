# -*- coding: utf-8 -*-
"""验收 · 演示文稿 PDF 缓存按「引擎 + 版式签名」隔离（R2）

缺陷形状：PPT 转换完成后，回调又把产物按**纯 MD5** 写进 pdf_cache/index.json。
演示文稿的 key 实际是 `{md5}_ppt{pp|wps|lo}[_o{版式签名}]`，于是云端订单按
纯 MD5 预查就会命中一份版式不对（甚至引擎不对）的 PDF。

本脚本用行为证明（不靠比对文案）：
  A. 不同版式签名的 cache_key 不同；find_cached_pdf 只命中同版式产物，不把纯 MD5 当缓存；
  B. PPT 转换回调（在线/离线两种）不生成 `<md5>.pdf`、不写纯 MD5 索引，只写带签名 key；
  C. 云端下载预查遇到 PPT 时不命中遗留的纯 MD5 缓存，而是继续下载；
  D. 页数分析（下载前预查 + 下载后回查）对 PPT 完全不调用通用 `_get_cached_pdf`；
  E. doc/docx/wps/rtf/md 的既有缓存引擎语义未被改动。

用法：PYTHONPATH= PYTHONIOENCODING=utf-8 <python> other/tests/verify_ppt_cache_isolation.py
"""
import atexit
import hashlib
import importlib
import json
import os
import shutil
import sys
import tempfile
import types
import uuid

try:
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")
except Exception:
    pass

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
TMP = tempfile.mkdtemp(prefix="hn_ppt_cache_iso_")
atexit.register(shutil.rmtree, TMP, True)
os.environ["APPDATA"] = os.path.join(TMP, "appdata")
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")
os.environ["HN_CLOUD_THUMB"] = "0"
sys.path.insert(0, LOCAL_TOOL)

import paths  # noqa: E402
import ppt_printer as P  # noqa: E402
import cloud_client as cc  # noqa: E402
import converter  # noqa: E402
from cloud_client import (  # noqa: E402
    CloudClient, CloudTask, cache_engine_for, pdf_cache_key,
)

ok_all = True
CHECKS = 0
FAILS = []


def check(name, cond, detail=""):
    global ok_all, CHECKS
    CHECKS += 1
    if not cond:
        ok_all = False
        FAILS.append(name)
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def _write(path, data=b"%PDF-1.4\n%%EOF\n"):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(data)


MD5 = "a" * 32
OPT_A = {"layout": "handouts", "slides_per_page": 4}
OPT_B = {"layout": "handouts", "slides_per_page": 6}

# ============================================================
print("=== A. 版式签名 / find_cached_pdf 行为 ===")
key_a = P.cache_key(MD5, "", "powerpoint", OPT_A)
key_b = P.cache_key(MD5, "", "powerpoint", OPT_B)
check("不同版式签名的 cache_key 不同", key_a != key_b and "_o" in key_a and "_o" in key_b,
      f"{key_a!r} vs {key_b!r}")
check("默认版式 key 仍是 {md5}_pptpp",
      P.cache_key(MD5, "", "powerpoint", None) == MD5 + "_pptpp")

cdir = os.path.join(TMP, "find_cache")
path_a = os.path.join(cdir, key_a + ".pdf")
path_b = os.path.join(cdir, key_b + ".pdf")
_write(path_a)
_write(path_b)
_orig_live = P.live_engines
P.live_engines = lambda: ["powerpoint"]
try:
    hit_a = P.find_cached_pdf(MD5, "", cache_dir=cdir, print_options=OPT_A)
    hit_b = P.find_cached_pdf(MD5, "", cache_dir=cdir, print_options=OPT_B)
    check("find_cached_pdf 只命中同版式产物",
          hit_a == path_a and hit_b == path_b and hit_a != hit_b,
          f"A={hit_a!r} B={hit_b!r}")
    # 纯 MD5 文件即使存在，也绝不能被 find_cached_pdf 当成演示文稿缓存。
    MD5_PURE = "b" * 32
    pure_only = os.path.join(cdir, MD5_PURE + ".pdf")
    _write(pure_only)
    check("find_cached_pdf 不把纯 MD5 文件当 PPT 缓存",
          P.find_cached_pdf(MD5_PURE, "", cache_dir=cdir, print_options=OPT_A) is None)
finally:
    P.live_engines = _orig_live

# ============================================================
print("\n=== B. PPT 转换回调不写纯 MD5 缓存，只写带签名索引 ===")

# convert_callback_mixin 依赖的 _GUI 只用于 CONVERT_CANCELLED；注入最小假模块，
# 避免 import gui 触发整套 PySide6 窗口/配置初始化。
fake_gui = types.ModuleType("gui")
fake_gui.APP_VERSION = "test"
fake_gui.CONVERT_CANCELLED = -1
fake_gui.cache_engine_for = cache_engine_for
fake_gui.pdf_cache_key = pdf_cache_key
sys.modules["gui"] = fake_gui
ccm = importlib.import_module("ui.mixins.convert_callback_mixin")


class _Job:
    def __init__(self, file_path, md5, display_name):
        self.file_path = file_path
        self.source_md5 = md5
        self.display_name = display_name
        self.cached_pdf = ""
        self.page_count = 0
        self.orientation = ""
        self.blank_tail = 0
        self.image_orientation = "auto"
        self.engine = "word"


class _Config:
    keep_temp_pdf = False
    default_task_options = {}
    tabs = {}


class _FakeCloud:
    def __init__(self):
        self.saved = []

    def _compute_md5_file(self, path):
        with open(path, "rb") as f:
            return hashlib.md5(f.read()).hexdigest()

    def _save_pdf_to_cache(self, *a, **k):
        self.saved.append((a, k))


class _Win(ccm.ConvertCallbackMixin):
    def __init__(self, job, cloud):
        self.jobs = [job]
        self._current_tab = "1"
        self._config = _Config()
        self._cloud_client = cloud
        self.logs = []
        self.current_jobs_set = False

    def _tab_jobs(self, tab_key):
        return self.jobs

    def _log(self, msg):
        self.logs.append(msg)

    def _detect_blank_tail(self, pdf):
        return 0

    def _settle_pdf_ready(self, *a, **k):
        return True

    def _set_current_jobs(self, jobs):
        self.current_jobs_set = True

    def _save_config(self):
        pass

    def _effective_md_engine(self, job):
        return ""


def _callback_case(label, ext, with_cloud):
    cdir_case = os.path.join(TMP, "cb_" + label)
    os.makedirs(cdir_case, exist_ok=True)
    md5 = hashlib.md5(label.encode("utf-8")).hexdigest()
    src = os.path.join(TMP, f"deck_{label}{ext}")
    with open(src, "wb") as f:
        f.write(b"PK-fake-pptx-fixture")
    keyed = os.path.join(cdir_case, P.cache_key(md5, "", "powerpoint", OPT_A) + ".pdf")
    _write(keyed)
    cloud = _FakeCloud() if with_cloud else None
    job = _Job(src, md5, os.path.basename(src))
    win = _Win(job, cloud)
    orig_cache_dir = paths.pdf_cache_dir
    paths.pdf_cache_dir = lambda: cdir_case
    try:
        win._on_convert_finished(0, src, keyed, 3, "landscape", "1")
    finally:
        paths.pdf_cache_dir = orig_cache_dir
    pure = os.path.join(cdir_case, md5 + ".pdf")
    idx_path = os.path.join(cdir_case, "index.json")
    idx = {}
    if os.path.isfile(idx_path):
        with open(idx_path, "r", encoding="utf-8") as f:
            idx = json.load(f)
    check(f"[{label}] 转换后不存在纯 MD5 缓存文件", not os.path.exists(pure), pure)
    check(f"[{label}] 带签名产物仍在", os.path.isfile(keyed))
    if with_cloud:
        check(f"[{label}] 云客户端未被调用 _save_pdf_to_cache", not cloud.saved, str(cloud.saved))
    expected_key = os.path.splitext(os.path.basename(keyed))[0]
    check(f"[{label}] 索引只写带引擎+版式签名的 key",
          expected_key in idx and md5 not in idx, f"keys={sorted(idx)}")


_callback_case("pptx_cloud", ".pptx", True)
_callback_case("ppt_offline", ".ppt", False)

# ============================================================
print("\n=== C. 云端下载预查不命中纯 MD5 的 PPT 缓存 ===")
cdir_dl = os.path.join(TMP, "cloud_dl")
md5_dl = "c" * 32
_write(os.path.join(cdir_dl, md5_dl + ".pdf"))
client = CloudClient(api_url="", ws_url="", token="t", client_id="ppt-cache-dl")
client._CACHE_DIR = cdir_dl
client._materialize_cached_file = lambda *a, **k: None
client._report_file_ready_if_scheduled = lambda *a, **k: None
client._spawn_thumb_upload = lambda *a, **k: None
_dl_calls = {"n": 0}


def _stub_download_with_retry(task, task_id, url, expected_md5, dest_holder):
    _dl_calls["n"] += 1
    raise RuntimeError("stub: 继续下载（无网络）")


client._download_with_retry = _stub_download_with_retry
task = CloudTask({
    "task_id": 99001,
    "file_name": "deck.pptx",
    "download_url": "http://127.0.0.1:9/never",
    "source_md5": md5_dl,
})
client._download_file_inner(task)
check("遗留纯 MD5 缓存存在时，PPT 仍继续下载而不是直接 ready",
      _dl_calls["n"] == 1 and task.status == "error" and not task.local_path,
      f"download_calls={_dl_calls['n']} status={task.status!r} local={task.local_path!r}")

# ============================================================
print("\n=== D. 页数分析对 PPT 不调用通用 MD5 缓存 ===")
cdir_an = os.path.join(TMP, "cloud_analysis")
md5_an = "d" * 32
_write(os.path.join(cdir_an, md5_an + ".pdf"))
client_an = CloudClient(api_url="", ws_url="", token="t", client_id="ppt-cache-an")
client_an._CACHE_DIR = cdir_an
_get_calls = []
_orig_get_cached = client_an._get_cached_pdf


def _spy_get_cached(md5, image_orientation="", engine=""):
    _get_calls.append((md5, image_orientation, engine))
    return _orig_get_cached(md5, image_orientation, engine)


client_an._get_cached_pdf = _spy_get_cached
client_an._convert_via_libreoffice = lambda *a, **k: None
_reports = []
client_an._report_page_count = lambda *a, **k: _reports.append((a, k))


class _RaisingConverter:
    def convert(self, *a, **k):
        raise RuntimeError("stub: 转换停止")


_orig_get_converter = converter.get_converter
converter.get_converter = lambda: _RaisingConverter()
_orig_http_get = cc.http_requests.get
_http_calls = {"n": 0}


class _FakeResp:
    headers = {}

    def raise_for_status(self):
        pass

    def iter_content(self, chunk_size=65536):
        yield b"PK-fake-pptx-download"


def _fake_http_get(url, timeout=120, stream=True, **kw):
    _http_calls["n"] += 1
    return _FakeResp()


cc.http_requests.get = _fake_http_get
file_id = "ppt_cache_iso_" + uuid.uuid4().hex
try:
    client_an._analyze_and_report_page_count(
        file_id, "http://127.0.0.1:9/never", "deck.pptx", md5_an)
finally:
    cc.http_requests.get = _orig_http_get
    converter.get_converter = _orig_get_converter

check("页数分析没有对 PPT 做任何通用 MD5 预查/回查",
      _get_calls == [], str(_get_calls))
check("页数分析确实走到下载步骤（说明没有提前命中纯 MD5）",
      _http_calls["n"] == 1, str(_http_calls))
check("分析转换失败时不上报伪造页数", _reports == [], str(_reports))

# ============================================================
print("\n=== E. 非 PPT 的既有缓存引擎语义保持不变 ===")
check("doc/docx/wps/rtf/md 的 cache_engine_for 结果未变",
      cache_engine_for(".doc", "word") == "word"
      and cache_engine_for(".docx", "wps") == "wps"
      and cache_engine_for(".wps", "wps") == "wps"
      and cache_engine_for(".rtf", "word") == "word"
      and cache_engine_for(".md", "", "browser") == "mdbrowser"
      and pdf_cache_key("f" * 32, "", "word") == "f" * 32 + "_eword")
check("cache_engine_for 对 PPT 不冒充 Word 引擎后缀",
      cache_engine_for(".ppt", "powerpoint") == ""
      and cache_engine_for(".pptx", "wps") == "")

print("\n" + "=" * 60)
print(f"PPT 缓存隔离验收：{CHECKS - len(FAILS)}/{CHECKS} 项通过"
      + (" ✅" if ok_all else " ❌ " + ", ".join(FAILS)))
sys.exit(0 if ok_all else 1)
