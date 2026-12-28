# -*- coding: utf-8 -*-
"""验收 · 转换加固（2026-12-28 审查 Y11/Y13/Y15/G1/G3/G4）

只读源码 + 桩掉外部程序，不启动真实 Office/LibreOffice/Pandoc/wkhtmltopdf，不联网。
"""
import inspect
import io
import os
import shutil
import sys
import tempfile
import types
from unittest import mock

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL = os.path.join(REPO, "local_print_tool")
SANDBOX = tempfile.mkdtemp(prefix="hn_conv_hard_")
os.environ["APPDATA"] = SANDBOX
sys.path.insert(0, LOCAL)
os.chdir(LOCAL)

import converter as C  # noqa: E402
import xlsx_printer as X  # noqa: E402

ok_all = True


def chk(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail and not cond else ""))


# ══════════════════════════════════════════════════════════════════
# Y11：Pandoc 不再自己抓资源；产物走安全 HTML 管线
# ══════════════════════════════════════════════════════════════════
src_dir = os.path.join(SANDBOX, "md_src")
os.makedirs(src_dir, exist_ok=True)
md_path = os.path.join(src_dir, "doc.md")
open(md_path, "w", encoding="utf-8").write("hello")
open(os.path.join(src_dir, "a.png"), "wb").write(b"\x89PNG\r\n\x1a\n" + b"0" * 32)
out_pdf = os.path.join(SANDBOX, "pandoc_out.pdf")
seen = {"pandoc_cmd": None, "wk_html": ""}


class _R:
    def __init__(self, rc=0):
        self.returncode = rc
        self.stderr = ""
        self.stdout = ""


def _fake_run(cmd, *a, **kw):
    if any(str(x).endswith("pandoc-stub") for x in cmd):
        seen["pandoc_cmd"] = list(cmd)
        out = cmd[cmd.index("-o") + 1]
        with open(out, "w", encoding="utf-8") as f:
            f.write('<html><head></head><body>'
                    '<img src="https://example.invalid/x.png">'
                    '<img src="a.png"></body></html>')
        return _R()
    # wkhtmltopdf：把收到的 HTML 记录下来并写出一个合法 PDF
    if any("wk-stub" in str(x) for x in cmd):
        seen["wk_html"] = open(cmd[-2], encoding="utf-8", errors="replace").read()
        with open(cmd[-1], "wb") as f:
            f.write(b"%PDF-1.4 fake")
        return _R()
    raise AssertionError("unexpected command: %r" % (cmd[:2],))


with mock.patch.object(C, "_find_pandoc", lambda: "pandoc-stub"), \
        mock.patch.object(C, "_find_wkhtmltopdf", lambda: "wk-stub"), \
        mock.patch.object(C.subprocess, "run", _fake_run):
    C._convert_md_via_pandoc("hello", md_path, out_pdf)

_pcmd = seen["pandoc_cmd"] or []
chk("Y11 pandoc 真的被调用", bool(_pcmd))
chk("Y11 pandoc 命令不含 --embed-resources", "--embed-resources" not in _pcmd)
chk("Y11 pandoc 命令不含 --resource-path", "--resource-path" not in _pcmd)
chk("Y11 远程图片在进入 wkhtmltopdf 前被剥离",
    "example.invalid" not in seen["wk_html"], seen["wk_html"][:160])
chk("Y11 本地图片仅按输入目录内联为 data URI",
    "data:image/png;base64," in seen["wk_html"])

# ══════════════════════════════════════════════════════════════════
# Y13：LibreOffice 主路径独立 profile + HOME + 非交互参数 + 超时进程树
# ══════════════════════════════════════════════════════════════════
lo_out = os.path.join(SANDBOX, "lo_out.pdf")
lo_src = os.path.join(SANDBOX, "in.docx")
open(lo_src, "wb").write(b"PK\x03\x04fake docx")
lo_calls = {}


class _FakePopen:
    def __init__(self, cmd, **kw):
        lo_calls["cmd"] = list(cmd)
        lo_calls["kw"] = kw
        outdir = cmd[cmd.index("--outdir") + 1]
        base = os.path.splitext(os.path.basename(lo_src))[0] + ".pdf"
        with open(os.path.join(outdir, base), "wb") as f:
            f.write(b"%PDF-1.4 fake")
        self.returncode = 0

    def communicate(self, timeout=None):
        return "", ""

    def kill(self):
        pass


with mock.patch.object(C, "_find_libreoffice", lambda: "soffice-stub"), \
        mock.patch.object(C.subprocess, "Popen", _FakePopen):
    C._convert_office_via_libreoffice(lo_src, lo_out)

cmd = lo_calls.get("cmd") or []
profiles = [x for x in cmd if x.startswith("-env:UserInstallation=")]
chk("Y13 主路径传独立 profile（恰好一个）", len(profiles) == 1, profiles)
chk("Y13 profile 指向临时目录", bool(profiles) and "/profile" in profiles[0])
chk("Y13 带 --norestore/--nolockcheck/--nofirststartwizard",
    all(x in cmd for x in ("--norestore", "--nolockcheck", "--nofirststartwizard")))
_env = (lo_calls.get("kw") or {}).get("env") or {}
_outdir = cmd[cmd.index("--outdir") + 1] if "--outdir" in cmd else ""
chk("Y13 HOME 指向本次独立 work_dir", bool(_env) and _env.get("HOME") == _outdir,
    f"HOME={_env.get('HOME')!r} outdir={_outdir!r}")
chk("Y13 产物已移动到目标路径", os.path.isfile(lo_out))

# ══════════════════════════════════════════════════════════════════
# Y15：COM 池超时后迟到产物不得覆盖目标；临时产物清理
# ══════════════════════════════════════════════════════════════════
pool_src = os.path.join(SANDBOX, "pool.docx")
open(pool_src, "wb").write(b"PK\x03\x04fake")
pool_dst = os.path.join(SANDBOX, "pool.pdf")
open(pool_dst, "wb").write(b"%PDF-1.4 ORIGINAL")


class _FakeDoc:
    def ExportAsFixedFormat(self, target, ExportFormat=17):
        with open(target, "wb") as f:
            f.write(b"%PDF-1.4 LATE")

    def Close(self, SaveChanges=0):
        pass


class _FakeApp:
    def __init__(self):
        self.Options = types.SimpleNamespace(UpdateLinksAtOpen=True)
        self.Documents = types.SimpleNamespace(Open=lambda *a, **k: _FakeDoc())


worker = C._ComPoolWorker("word", "Word", 0)
worker._app = _FakeApp()
job = C._PoolJob(pool_src, pool_dst)
job.timed_out = True
worker._convert_one(job)
chk("Y15 超时后迟到产物不覆盖目标文件",
    open(pool_dst, "rb").read() == b"%PDF-1.4 ORIGINAL")
left = [f for f in os.listdir(SANDBOX) if f.startswith("pool.pdf.pool-")]
chk("Y15 迟到临时产物被清理", not left, left)

job2 = C._PoolJob(pool_src, pool_dst)
worker._convert_one(job2)
chk("Y15 未超时任务正常原子替换目标",
    open(pool_dst, "rb").read() == b"%PDF-1.4 LATE")

# ══════════════════════════════════════════════════════════════════
# G1：LibreOffice 表格分支也校验 PDF 产物
# ══════════════════════════════════════════════════════════════════
xls_src = os.path.join(SANDBOX, "t.xlsx")
open(xls_src, "wb").write(b"PK\x03\x04")
xls_out = os.path.join(SANDBOX, "t.pdf")


def _fake_lo_bad(src, out):
    open(out, "wb").write(b"not a pdf")


with mock.patch.object(C, "_convert_office_via_libreoffice", _fake_lo_bad):
    try:
        X._export_with_libreoffice(xls_src, xls_out)
        raised_bad = False
    except Exception:
        raised_bad = True
chk("G1 xlsx LO 分支拒绝非 PDF 产物", raised_bad)


def _fake_lo_good(src, out):
    open(out, "wb").write(b"%PDF-1.4 ok")


with mock.patch.object(C, "_convert_office_via_libreoffice", _fake_lo_good):
    res = X._export_with_libreoffice(xls_src, xls_out)
chk("G1 xlsx LO 分支接受合法 PDF", bool(res and res.engine == "libreoffice"))

# ══════════════════════════════════════════════════════════════════
# G3：预热走复用池；复用用户 Excel 前后快照/恢复；G4 死代码已删
# ══════════════════════════════════════════════════════════════════
ww = inspect.getsource(C.start_word_warmup)
wp = inspect.getsource(C.start_wps_warmup)
chk("G3 Word 预热改为池预热", 'warm_office_pool("word")' in ww and "threading.Thread" not in ww)
chk("G3 WPS 预热改为池预热", 'warm_office_pool("wps")' in wp and "threading.Thread" not in wp)
_export_src = inspect.getsource(X._export_with_com)
chk("G3 复用用户实例前快照、finally 恢复",
    "_snapshot_user_app(app)" in _export_src and "_restore_user_app(app" in _export_src)
_dummy = types.SimpleNamespace(Visible=False, DisplayAlerts=False, EnableEvents=False,
                               Interactive=False, AskToUpdateLinks=False, AutomationSecurity=3)
_snap = X._snapshot_user_app(_dummy)
_dummy.Visible = True
_dummy.DisplayAlerts = True
_dummy.Interactive = True
X._restore_user_app(_dummy, _snap, "Excel")
chk("G3 用户实例属性恢复原值",
    (_dummy.Visible, _dummy.DisplayAlerts, _dummy.Interactive) == (False, False, False))
chk("G4 三套旧 COM 页数函数已删除",
    not any(hasattr(C, n) for n in ("_get_com_page_counts_batch", "_get_word_page_count",
                                    "_get_wps_page_count")))

shutil.rmtree(SANDBOX, ignore_errors=True)
if ok_all:
    print("\n转换加固验收：全部通过")
    sys.exit(0)
print("\n转换加固验收：存在失败")
sys.exit(1)
