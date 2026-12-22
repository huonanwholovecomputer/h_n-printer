# -*- coding: utf-8 -*-
"""验收 · Markdown 无头浏览器修复 / md_engine 透传 / .md 真 PDF 缩略图（2026-12 P1）

本机实测 + 静态/行为判据：
  ① 无头 Edge 转无公式 .md 真的出 PDF（不回落 wkhtmltopdf）——把 wk 路径打桩成抛错即可证明；
  ② 普通文档分支用严格 CSP（script-src 'none'）代替 --blink-settings=scriptEnabled=false：
     嵌入 <script> 不执行、正常内容照常出 PDF；
  ③ PrintJob.md_engine 序列化白名单归一；effective_md_engine 任务自带优先；
  ④ PrintWorker 兜底转换 / ConvertWorker / 缓存键按任务 md_engine 走；
  ⑤ cloud_client 下载查缓存与 CloudTask 按 md_engine 隔离；缓存命中时不串引擎；
  ⑥ cloud_thumb.make_pages：.md 有 pdf_path 走 PDF 多页；无 pdf_path 才回落源码图；
  ⑦ 页数分析顺手回传前 12 页 p 档（带 engine）的接线（真实 PDF 调用 _upload_md_previews）。
"""
import os
import re
import sys
import tempfile

sys.stdout = __import__("io").TextIOWrapper(
    sys.stdout.buffer, encoding="utf-8", errors="replace", line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
SANDBOX = tempfile.mkdtemp(prefix="hn_md_browser_")
os.environ["APPDATA"] = SANDBOX
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


import converter  # noqa: E402
import printer_config as P  # noqa: E402
import cloud_thumb  # noqa: E402
import cloud_client  # noqa: E402


def _pdf_text(path:
               str) -> str:
    try:
        import fitz
        with fitz.open(path) as doc:
            return "".join(pg.get_text() for pg in doc)
    except Exception:  # noqa: BLE001
        return ""


def _make_pdf(path: str, pages: int):
    import fitz
    doc = fitz.open()
    for i in range(pages):
        pg = doc.new_page(width=595, height=842)
        pg.insert_text((72, 120), f"PAGE {i + 1} 第 {i + 1} 页", fontsize=24)
    doc.save(path)
    doc.close()


print("=== ① 无头浏览器输出无公式 Markdown（不再回落 wkhtmltopdf） ===")
MD = os.path.join(SANDBOX, "plain.md")
with open(MD, "w", encoding="utf-8") as fh:
    fh.write("# 标题\n\n这是普通段落，无公式。\n\n| a | b |\n|---|---|\n| 1 | 2 |\n")
    PDF_OUT = os.path.join(SANDBOX, "plain.pdf")
browser = converter._find_headless_browser()
if not browser:
    print("[SKIP] 本机没有无头浏览器（Edge/Chrome），跳过真实转换")
else:
    orig_wk = converter._convert_html_to_pdf

    def _boom(*a, **k):
        raise AssertionError("browser 引擎不应该回落到 wkhtmltopdf")

    converter._convert_html_to_pdf = _boom
    err = ""
    try:
        converter._convert_markdown_to_pdf(MD, PDF_OUT, "browser")
    except Exception as e:  # noqa: BLE001
        err = repr(e)
    finally:
        converter._convert_html_to_pdf = orig_wk
    ok_pdf = os.path.isfile(PDF_OUT) and open(PDF_OUT, "rb").read(5) == b"%PDF-"
    check("★ ① browser 引擎处理无公式 .md 真出 PDF（未回落 wk）", ok_pdf, err or PDF_OUT)
    check("① 产物含正文文本", "普通段落" in _pdf_text(PDF_OUT))

print("\n=== ② 严格 CSP：内嵌脚本不执行、正常内容照常出 PDF ===")
SRC = open(os.path.join(LOCAL_TOOL, "converter.py"), encoding="utf-8").read()
check("② 源码不再用 --blink-settings=scriptEnabled=false",
      "--blink-settings" not in SRC)
check("② 普通文档分支注入 Content-Security-Policy",
      'Content-Security-Policy' in SRC and "script-src 'none'" in SRC)
if browser:
    HTML = ("<html><head><meta charset='utf-8'></head><body><p>SAFE_TEXT</p>"
            "<script>document.body.innerHTML='SCRIPT_RAN'</script></body></html>")
    O2 = os.path.join(SANDBOX, "csp.pdf")
    try:
        converter._convert_html_via_browser(HTML, O2, math=False)
        text2 = _pdf_text(O2)
        check("★ ② CSP 阻止内嵌 <script> 执行（PDF 里只有 SAFE_TEXT）",
              "SAFE_TEXT" in text2 and "SCRIPT_RAN" not in text2, text2[:120])
    except Exception as e:  # noqa: BLE001
        check("★ ② CSP 阻止内嵌脚本且正常出 PDF", False, repr(e))
else:
    print("[SKIP] 无浏览器，跳过 CSP 实测")

print("\n=== ③ PrintJob.md_engine 与 effective_md_engine ===")
for val, want in (("browser", "browser"), ("PANDOC", "pandoc"), ("", ""),
                  ("firefox", "auto"), (None, "")):
    got = P.normalize_md_engine(val, allow_empty=True)
    check(f"normalize_md_engine({val!r}) == {want!r}", got == want, repr(got))
job = P.PrintJob(file_path="a.md", md_engine="browser")
check("PrintJob.to_dict 带 md_engine", job.to_dict().get("md_engine") == "browser")
check("PrintJob.from_dict 保留合法 md_engine",
      P.PrintJob.from_dict({"file_path": "a.md", "md_engine": "pandoc"}).md_engine == "pandoc")
check("PrintJob.from_dict 非法值按白名单归一成 auto",
      P.PrintJob.from_dict({"file_path": "a.md", "md_engine": "firefox"}).md_engine == "auto")


class _J:
    def __init__(self, md_engine):
        self.md_engine = md_engine


opts = {"md_engine": "browser"}
check("effective_md_engine：任务自带优先", P.effective_md_engine(_J("pandoc"), opts) == "pandoc")
check("effective_md_engine：空串跟随全局默认", P.effective_md_engine(_J(""), opts) == "browser")
check("effective_md_engine：全局非法值回落 auto",
      P.effective_md_engine(_J(""), {"md_engine": "firefox"}) == "auto")

print("\n=== ④ GUI 接线（PrintWorker / ConvertWorker / 缓存键按任务 md_engine） ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
GUI_SRC = read_gui_tree_text().replace("_GUI.", "")
check("④ MainWindow._effective_md_engine 接受 job",
      "def _effective_md_engine(self, job=None)" in GUI_SRC)
check("★ ④ PrintWorker 兜底转换传 md_engine",
      "md_engine=self._effective_md_engine(job)" in GUI_SRC)
check("④ 启动 PrintWorker 前注入全局默认引擎",
      "worker.set_md_engine_default(self._effective_md_engine())" in GUI_SRC)
check("④ PrintWorker 定义 set_md_engine_default / _effective_md_engine",
      "def set_md_engine_default(" in GUI_SRC and "def _effective_md_engine(self, job)" in GUI_SRC)
check("④ _start_convert_worker 缓存键按该任务引擎",
      re.search(r"_cache_engine = cache_engine_for\(\s*file_path, engine, self\._effective_md_engine\(_job_ref\)\)",
                GUI_SRC) is not None)
check("④ ConvertWorker 注入按任务 md_engine",
      "_md_eng = self._effective_md_engine(_job_ref)" in GUI_SRC)
check("④ 云端任务落地把 task.md_engine 写进 PrintJob",
      "md_engine=normalize_md_engine(getattr(task, \"md_engine\", \"\"), allow_empty=True)" in GUI_SRC)
check("④ 云端任务 md 无缓存时起转换线程",
      'if ext in (".md", ".markdown", ".mdown", ".mkd") and task.local_path and not cached_pdf:' in GUI_SRC)

print("\n=== ⑤ cloud_client：CloudTask / 下载缓存按 md_engine 隔离 ===")
for eng, want in (("browser", "mdbrowser"), ("pandoc", "mdpandoc"),
                  ("wkhtmltopdf", "mdwkhtmltopdf"), ("auto", ""), ("", "")):
    got = cloud_client.cache_engine_for("a.md", "", eng)
    check(f"cache_engine_for('a.md', md_engine={eng!r}) == {want!r}", got == want, repr(got))
task = cloud_client.CloudTask({"task_id": 7, "file_name": "a.md",
                               "options": {"md_engine": "browser"}})
check("CloudTask 读取 options.md_engine", task.md_engine == "browser", task.md_engine)
check("CloudTask.to_dict 带 md_engine", task.to_dict().get("md_engine") == "browser")
bad_task = cloud_client.CloudTask({"task_id": 8, "file_name": "a.md",
                                   "options": {"md_engine": "firefox"}})
check("CloudTask 非法 md_engine 归一成空串", bad_task.md_engine == "")

CC_SRC = open(os.path.join(LOCAL_TOOL, "cloud_client.py"), encoding="utf-8").read()
check("⑤ _download_file_inner 的 md 缓存查键按 task.md_engine",
      re.search(r"_dl_cache_engine = cache_engine_for\(\s*task\.file_name, \"\", resolve_task_md_engine\(getattr\(task, \"md_engine\", \"\"\)\)\)",
                CC_SRC) is not None)

# 行为测试：真实 CloudClient（不联网）调 _download_file_inner，记录查缓存时的引擎参数
client = cloud_client.CloudClient(api_url="", ws_url="", token="t", client_id="md-verify")
seen = []
client._get_cached_pdf = lambda md5, ori="", engine="": (seen.append(engine) or (None, None))


class _StopDownload(Exception):
    pass


client._download_with_retry = lambda *a, **k: (_ for _ in ()).throw(_StopDownload())
for eng in ("browser", "pandoc", "auto", ""):
    seen.clear()
    t = cloud_client.CloudTask({"task_id": 9, "file_name": "x.md", "source_md5": "a" * 32,
                                "download_url": "http://127.0.0.1:1/x",
                                "options": {"md_engine": eng}})
    try:
        client._download_file_inner(t)
    except _StopDownload:
        pass
    want = {"browser": "mdbrowser", "pandoc": "mdpandoc"}.get(eng, "")
    check(f"下载缓存查键带 md 引擎 {eng!r} → {want!r}", seen == [want], repr(seen))

# 空串（老后端/未指定）跟随本机默认引擎（显式 auto 仍是 auto）
seen.clear()
_orig_default = cloud_client.local_default_md_engine
cloud_client.local_default_md_engine = lambda: "pandoc"
try:
    t = cloud_client.CloudTask({"task_id": 10, "file_name": "x.md", "source_md5": "b" * 32,
                                "download_url": "http://127.0.0.1:1/x",
                                "options": {"md_engine": ""}})
    try:
        client._download_file_inner(t)
    except _StopDownload:
        pass
    check("★ 空 md_engine 跟随本机默认（pandoc）查缓存", seen == ["mdpandoc"], repr(seen))
finally:
    cloud_client.local_default_md_engine = _orig_default

print("\n=== ⑥ cloud_thumb.make_pages：.md 优先用真 PDF 多页 ===")
MD3 = os.path.join(SANDBOX, "three.md")
with open(MD3, "w", encoding="utf-8") as fh:
    fh.write("# 标题\n\n多页 Markdown 正文\n")
PDF3 = os.path.join(SANDBOX, "three.pdf")
_make_pdf(PDF3, 3)
pages_pdf = cloud_thumb.make_pages(MD3, "three.md", pdf_path=PDF3, max_pages=5, edge=640)
check("★ ⑥ .md 有 pdf_path ⇒ 按 PDF 多页出图（3 页）",
      len(pages_pdf) == 3 and [p[0] for p in pages_pdf] == [1, 2, 3],
      str([p[0] for p in pages_pdf]))
pages_txt = cloud_thumb.make_pages(MD3, "three.md", max_pages=5, edge=640)
check("⑥ .md 无 pdf_path ⇒ 回落源码图（1 页）", len(pages_txt) == 1)
check("⑥ .txt 即使给了 pdf_path 仍按文本 1 页（行为不变）",
      len(cloud_thumb.make_pages(MD3, "three.txt", pdf_path=PDF3)) == 1)

print("\n=== ⑦ 页数分析顺手回传前 12 页 p 档（带 engine） ===")
got_up = {}


def _fake_upload(file_id, pages, label="", size="z", engine=""):
    got_up.update(file_id=file_id, pages=len(pages), label=label, size=size, engine=engine)
    return len(pages)


client.upload_thumb_pages = _fake_upload
client._upload_md_previews("fid-md", "three.md", PDF3, "browser")
check("★ ⑦ _upload_md_previews 传 p 档 + 最多 12 页 + engine=browser",
      got_up.get("size") == "p" and got_up.get("pages") == 3
      and got_up.get("engine") == "browser" and got_up.get("file_id") == "fid-md",
      str(got_up))
check("⑦ 分析转换分支调用 converter.convert(md_engine=...) 并写引擎隔离缓存",
      "md_engine=_md_engine or \"auto\"" in CC_SRC
      and "engine=_cache_engine" in CC_SRC
      and "_upload_md_previews(file_id, file_name, temp_pdf, _md_engine)" in CC_SRC)

if browser:
    print("\n=== ⑧ 真实 _analyze_and_report_page_count：下载 md → 按 engine 转换/缓存/回报/回传预览 ===")
    import http.server
    import threading

    class _H(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            body = "# 分析文档\n\n正文第一段。\n".encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "text/markdown; charset=utf-8")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *a, **k):
            pass

    srv = http.server.ThreadingHTTPServer(("127.0.0.1", 0), _H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    an_cache = tempfile.mkdtemp(prefix="hn_md_analysis_")
    client._CACHE_DIR = an_cache
    client._schedule_cache_cleanup = lambda: None
    reports = []
    client._report_page_count = (
        lambda file_id, file_name, pc, ori, md_engine="":
        reports.append((file_id, file_name, pc, ori, md_engine)))
    got_up.clear()
    try:
        client._analyze_and_report_page_count(
            "fid-analyze", f"http://127.0.0.1:{srv.server_address[1]}/doc.md",
            "doc.md", "", allow_cloud_com=False, md_engine="browser")
    finally:
        srv.shutdown()
    check("★ ⑧ 真实分析回报真实页数与 md_engine=browser",
          len(reports) == 1 and reports[0][2] >= 1 and reports[0][4] == "browser",
          str(reports))
    check("⑧ 分析写出引擎隔离缓存（<md5>_mdbrowser.pdf）",
          any(n.endswith("_mdbrowser.pdf") for n in os.listdir(an_cache)),
          str(os.listdir(an_cache)))
    check("⑧ 分析顺手回传 p 档预览（engine=browser）",
          got_up.get("engine") == "browser" and got_up.get("size") == "p"
          and got_up.get("pages", 0) >= 1, str(got_up))

print("\n" + ("=" * 60))
print("结果：" + ("全部通过" if ok_all else "存在失败项"))
sys.exit(0 if ok_all else 1)
