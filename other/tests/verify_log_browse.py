# -*- coding: utf-8 -*-
"""验收 · 按文件拉取设备日志（2026-12-03 现场：拉日志必掉线）

现场形状（成员B那台机器，日志已累积 ≥15MB）：
  · 本地工具「日志管理 → 收集所有在线设备日志」一点，云端连接立刻被服务端拆掉，
    日志里是 `📋 已回报本机日志（… 165380 字节）` 紧跟 `☁ 已断开云端连接`；
  · 根因：设备把日志尾部整体塞进一个 `logs` 事件，python-socketio 用
    ensure_ascii=True 序列化，中文一字 3 字节 → 6 字节 `\\uXXXX`，165KB 日志约 1MB JSON；
    服务端 engineio `max_http_buffer_size=262144` 触发 `packet is too large` → 拆连接。
    该上限是 S1-07 有意收紧的（verify_socket_event_limits 钉死 262144），不能调大。

修法（本脚本验收的东西）：
  A. `daily_log`：`list_log_files` / `read_slice`（行对齐、分片不重不漏、防目录穿越）；
  B. 单帧预算：`clip_for_json` 把任意大的日志压到 JSON ≤ 160KB，且**反向自证**
     165KB 中文原文的 JSON 确实超过 262144（证明旧路径必炸）；
  C. 后端：`/api/log/devices`、`/api/log/browse`（list/read、鉴权、离线、超时、越权名）
     与 `log_files` / `log_chunk` 回报管线（用假 emit 做确定性回放）；
  D. 静态接线：客户端两处回报都过 clip_for_json、连上时声明 log_proto=2、GUI 已换成
     新窗口且不再 processEvents 忙等。

用法：PYTHONUTF8=1 python other/tests/verify_log_browse.py   （exit 0 = 全部通过）
"""
import io
import json
import os
import re
import shutil
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LP = os.path.join(REPO, "local_print_tool")
BE = os.path.join(REPO, "mobile_apps", "printer-backend")
sys.path.insert(0, LP)

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def read(path):
    with open(path, "r", encoding="utf-8", errors="replace") as f:
        return f.read()


import daily_log  # noqa: E402

# ============================================================
# A. daily_log：列文件 / 按段读
# ============================================================
print("=== A. daily_log 列文件与分片读 ===")
TMP = tempfile.mkdtemp(prefix="hn_logbrowse_")
try:
    LINES = [f"2026-12-03 10:00:{i:02d} 第 {i} 行：打印一页 你好 world\n" for i in range(60)]
    BODY = "".join(LINES)
    with open(os.path.join(TMP, "2026-12-03.log"), "w", encoding="utf-8", newline="") as f:
        f.write(BODY)
    with open(os.path.join(TMP, "empty.log"), "w", encoding="utf-8"):
        pass
    with open(os.path.join(TMP, "noeol.log"), "w", encoding="utf-8", newline="") as f:
        f.write("a\nb\nc")                      # 末行没有换行
    with open(os.path.join(TMP, "notes.txt"), "w", encoding="utf-8") as f:
        f.write("不是日志")
    os.makedirs(os.path.join(TMP, "subdir"), exist_ok=True)

    files = daily_log.list_log_files(TMP)
    names = [f["name"] for f in files]
    check("list_log_files 只列 *.log（.txt/目录不进清单）",
          "notes.txt" not in names and "subdir" not in names, str(names))
    check("list_log_files 按文件名升序（按天文件天然按日期）", names == sorted(names), str(names))
    check("list_log_files 带 size/daily 字段",
          all({"name", "size", "mtime", "daily"} <= set(f) for f in files))
    daily = {f["name"]: f["daily"] for f in files}
    check("daily 标记只对 YYYY-MM-DD.log 为真",
          daily.get("2026-12-03.log") is True and daily.get("empty.log") is False, str(daily))

    # 分片循环拼回原文（48KB 预算下用小片模拟多次往返）
    chunks, off, guard = [], 0, 0
    while guard < 500:
        guard += 1
        res = daily_log.read_slice(TMP, "2026-12-03.log", off, max_bytes=100)
        check_ok = res.get("ok")
        if not check_ok:
            break
        chunks.append(res["content"])
        if res["eof"]:
            break
        off = res["next_offset"]
    joined = "".join(chunks)
    check("分片读拼回来与原文逐字节相等（不重不漏）", joined == BODY,
          f"{len(joined)} vs {len(BODY)}")
    check("每片（非结尾）都以换行收尾，不会切出半行",
          all(c.endswith("\n") for c in chunks[:-1]),
          repr([c[-3:] for c in chunks[:3]]))
    check("分片数合理（100 字节片 → 至少 10 片）", len(chunks) >= 10, str(len(chunks)))

    # offset 落在行中间：必须跳到下一行行首
    res = daily_log.read_slice(TMP, "2026-12-03.log", 5, max_bytes=200)
    check("offset 落在行中间 → 对齐到下一行行首",
          res["start"] > 5 and res["content"].startswith("2026-12-03 10:00:01"), repr(res["content"][:40]))

    # 末行无换行：仍要读得到，且 eof 为真
    res = daily_log.read_slice(TMP, "noeol.log", 0, max_bytes=4096)
    check("末行没有换行也能读到（eof=True）", res["ok"] and res["eof"] and res["content"] == "a\nb\nc",
          repr(res["content"]))

    # offset 超过文件长度
    res = daily_log.read_slice(TMP, "noeol.log", 9999, max_bytes=100)
    check("offset 超过文件长度 → 空内容 + eof", res["ok"] and res["eof"] and res["content"] == "")

    # 空文件
    res = daily_log.read_slice(TMP, "empty.log", 0, max_bytes=100)
    check("空日志文件 → ok + eof", res["ok"] and res["eof"] and res["content"] == "")

    # 非法文件名（目录穿越 / 非 .log / 不存在）
    for bad in ("../2026-12-03.log", "..\\2026-12-03.log", "/etc/passwd", "notes.txt",
                "", "subdir/../2026-12-03.log"):
        res = daily_log.read_slice(TMP, bad, 0, max_bytes=64)
        if res.get("ok"):
            break
    check("非法/穿越/非 .log 名字一律拒绝", not res.get("ok"), str(res.get("error"))[:60])
    check("resolve_log_name 对绝对路径返回空", daily_log.resolve_log_name(TMP, r"C:\Windows\x.log") == "")

    # ============================================================
    # B. 单帧 JSON 预算（反向自证旧路径必炸）
    # ============================================================
    print("=== B. 单帧 JSON 预算 ===")
    # 现场日志的形状：中文占多数（日志正文里的状态/原因文案），夹带时间戳与 ASCII
    unit = ("2026-12-03 18:47:29 ☁ 已回报本机日志（云端日志收集, 165380 字节）"
            "重连失败，远程主机强迫关闭了一个现有的连接。\n")
    big = unit * (165 * 1024 // len(unit.encode("utf-8")))
    raw_bytes = len(big.encode("utf-8"))
    full_json = daily_log.json_size(big)
    check("现场 165KB 中文日志 → 旧路径 JSON 必然超过 256KB（这就是掉线根因）",
          full_json > 262144, f"原始 {raw_bytes}B → JSON {full_json}B")

    clipped, was_clipped = daily_log.clip_for_json(big, 160 * 1024)
    check("clip_for_json 把 JSON 压到 160KB 以内",
          daily_log.json_size(clipped) <= 160 * 1024,
          f"JSON {daily_log.json_size(clipped)}B")
    check("裁剪是保留尾部（新日志在后面）且不是空串",
          was_clipped and clipped and big.endswith(clipped))
    check("裁剪后的内容仍以完整行开头", clipped.startswith("2026-12-03"))
    small, c2 = daily_log.clip_for_json("短日志\n", 160 * 1024)
    check("没超预算时原样返回（不裁剪）", small == "短日志\n" and c2 is False)

    # 客户端/服务端常量必须一致
    cc_src = read(os.path.join(LP, "cloud_client.py"))
    m = re.search(r"^LOG_JSON_MAX_BYTES = (\d+)", cc_src, re.M)
    m2 = re.search(r"^_LOG_JSON_MAX_BYTES = (\d+)", read(os.path.join(BE, "core", "state.py")), re.M)
    check("客户端与服务端的单帧 JSON 预算一致",
          bool(m and m2) and int(m.group(1)) == int(m2.group(1)),
          f"{m.group(1) if m else '?'} vs {m2.group(1) if m2 else '?'}")
    check("单帧预算 < engineio 上限 262144（留足转义余量）",
          bool(m) and int(m.group(1)) < 262144, m.group(1) if m else "")
finally:
    shutil.rmtree(TMP, ignore_errors=True)

# ============================================================
# C. 后端端点 + 回报管线
# ============================================================
print("=== C. 后端 /api/log/devices、/api/log/browse ===")
_tmp = tempfile.mkdtemp(prefix="hn_logbrowse_be_")
_dst = os.path.join(_tmp, "printer-backend")
shutil.copytree(BE, _dst, ignore=shutil.ignore_patterns(
    "__pycache__", "orders.db", "users.db", "uploads", "logs"))
# 可选：用一份指定的 app.py 覆盖（部署前拿线上版本做同一套判据）
_override = os.environ.get("VERIFY_APP_OVERRIDE", "").strip()
if _override:
    print(f"    （app.py 来自覆盖路径: {_override}）")
    shutil.copyfile(_override, os.path.join(_dst, "app.py"))
sys.path.insert(0, _dst)
os.chdir(_dst)
try:
    import app as backend  # noqa: E402
except Exception as e:                                # pragma: no cover
    print(f"✗ 无法导入 app.py: {e}")
    sys.exit(1)

TOKEN = "log-browse-token"
backend.PRINTER_TOKEN = TOKEN
backend.init_db()
cli = backend.app.test_client()
HDR = {"X-Printer-Token": TOKEN}

# 造两台"在线设备"：devA 声明 V2，devB 是旧客户端
import datetime as _dt  # noqa: E402

for cid in ("devA", "devB"):
    backend.printer_clients[cid] = {"sid": f"sid-{cid}", "heartbeat": _dt.datetime.now(),
                                    "connected_at": _dt.datetime.now()}
backend.register_device("devA", "成员B-电脑", log_proto=2)
backend.register_device("devB", "老版本电脑")

emitted = []


def _fake_emit(event, data=None, to=None, **kw):
    """把服务端下发的事件假执行：立刻用对应回报喂回等待槽。"""
    emitted.append((event, dict(data or {}), to))
    rid = (data or {}).get("request_id")
    if event == "request_log_files":
        backend._log_browse_deliver(rid, {
            "files": [{"name": "2026-12-02.log", "size": 15360, "mtime": 1764700000, "daily": True},
                      {"name": "2026-12-03.log", "size": 165380, "mtime": 1764710000, "daily": True}],
            "proto": 2})
    elif event == "request_log_chunk":
        backend._log_browse_deliver(rid, {
            "name": data.get("name"), "offset": data.get("offset"),
            "content": "2026-12-03 18:47:29 第一行\n2026-12-03 18:47:30 第二行\n",
            "next_offset": data.get("offset", 0) + 74, "eof": True, "size": 74})
    return None


_orig_emit = backend.socketio.emit
backend.socketio.emit = _fake_emit
try:
    r = cli.get("/api/log/devices", headers=HDR)
    data = r.get_json() or {}
    devs = {d["client_id"]: d for d in data.get("devices") or []}
    check("GET /api/log/devices 列出设备并带 log_proto/online",
          r.status_code == 200 and data.get("success")
          and devs.get("devA", {}).get("log_proto") == 2
          and devs.get("devA", {}).get("online") is True
          and devs.get("devB", {}).get("log_proto") == 0, str(sorted(devs)))

    r = cli.post("/api/log/browse", json={"client_id": "devA", "action": "list"}, headers=HDR)
    data = r.get_json() or {}
    names = [f["name"] for f in data.get("files") or []]
    check("browse list 拿到远端文件清单",
          r.status_code == 200 and data.get("success") and names == ["2026-12-02.log", "2026-12-03.log"],
          str(names))
    check("list 下发的事件名是 request_log_files（V2 协议）",
          emitted and emitted[-1][0] == "request_log_files" and emitted[-1][2] == "sid-devA",
          str(emitted[-1][:3] if emitted else None))

    r = cli.post("/api/log/browse", json={"client_id": "devA", "action": "read",
                                          "name": "2026-12-03.log", "offset": 0,
                                          "max_bytes": 1024}, headers=HDR)
    data = r.get_json() or {}
    check("browse read 返回内容/next_offset/eof/size",
          r.status_code == 200 and data.get("success") and "第一行" in (data.get("content") or "")
          and data.get("eof") is True and data.get("next_offset") == 74 and data.get("size") == 74,
          str({k: data.get(k) for k in ("success", "next_offset", "eof", "size")}))
    check("read 下发的事件名是 request_log_chunk 且带 name/offset/max_bytes",
          emitted[-1][0] == "request_log_chunk"
          and emitted[-1][1].get("name") == "2026-12-03.log"
          and int(emitted[-1][1].get("max_bytes") or 0) <= 64 * 1024, str(emitted[-1][1])[:120])

    r = cli.post("/api/log/browse", json={"client_id": "devA", "action": "read",
                                          "name": "../orders.db"}, headers=HDR)
    check("read 拒绝带路径分隔符的文件名（400）", r.status_code == 400, str(r.status_code))
    r = cli.post("/api/log/browse", json={"action": "list"}, headers=HDR)
    check("缺 client_id → 400", r.status_code == 400, str(r.status_code))
    r = cli.post("/api/log/browse", json={"client_id": "devA", "action": "wipe"}, headers=HDR)
    check("非法 action → 400", r.status_code == 400, str(r.status_code))
    r = cli.post("/api/log/browse", json={"client_id": "devA", "action": "list"})
    check("无 token → 403（不泄露设备日志）", r.status_code == 403, str(r.status_code))

    r = cli.post("/api/log/browse", json={"client_id": "ghost", "action": "list"}, headers=HDR)
    data = r.get_json() or {}
    check("设备不在线 → success=false + 明确文案",
          data.get("success") is False and "不在线" in (data.get("message") or ""),
          str(data.get("message")))

    # 超时路径：V2 设备不回包 / 旧客户端根本不支持
    backend._LOG_BROWSE_WAIT = 0.25
    backend.socketio.emit = lambda *a, **k: None
    import time as _time  # noqa: E402
    t0 = _time.time()
    data = cli.post("/api/log/browse", json={"client_id": "devA", "action": "list"},
                    headers=HDR).get_json() or {}
    dt = _time.time() - t0
    check("V2 设备不回包 → 超时（≤1.5s）且文案提示重试",
          data.get("success") is False and "没有回报" in (data.get("message") or "") and dt < 1.5,
          f"{dt:.2f}s / {data.get('message')}")
    data = cli.post("/api/log/browse", json={"client_id": "devB", "action": "list"},
                    headers=HDR).get_json() or {}
    check("旧客户端（log_proto=0）→ 提示升级到最新版",
          data.get("success") is False and "版本过旧" in (data.get("message") or ""),
          str(data.get("message")))

    check("collect_all 的尾部上限已降到 64KB（旧 200KB 必超帧）",
          backend._COLLECT_LOG_MAX_BYTES == 64 * 1024, str(backend._COLLECT_LOG_MAX_BYTES))
    r = cli.post("/api/log/collect_all", json={"timeout": 3}, headers=HDR)
    data = r.get_json() or {}
    check("collect_all 仍可用（无设备时 success + 空清单）",
          r.status_code == 200 and data.get("success") is True, str(r.status_code))
finally:
    backend.socketio.emit = _orig_emit
    try:
        os.chdir(REPO)
        shutil.rmtree(_tmp, ignore_errors=True)
    except OSError:
        pass

# ============================================================
# D. 静态接线
# ============================================================
print("=== D. 静态接线 ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
app_src = read_backend_tree_text()
cc_src = read(os.path.join(LP, "cloud_client.py"))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_gui_tree_text  # noqa: E402
gui_src = read_gui_tree_text().replace("_GUI.", "")
dlg_src = read(os.path.join(LP, "log_manager_dialog.py"))

check("服务端两个回报 handler 走统一装饰器",
      '@_APP.sio_event("log_files")' in app_src and '@_APP.sio_event("log_chunk")' in app_src)
check("服务端仍保持 256KB 单帧上限（S1-07 不许调大）",
      "max_http_buffer_size=262144" in app_src)
check("collect_all 下发事件里带 json_max_bytes",
      '"json_max_bytes": _APP._LOG_JSON_MAX_BYTES' in app_src
      or '"json_max_bytes": _LOG_JSON_MAX_BYTES' in app_src)
check("设备注册表记录 log_proto（连接时解析、可区分旧客户端）",
      "log_proto=_log_proto" in app_src and 'entry["log_proto"]' in app_src)
check("客户端连上时声明 log_proto",
      "log_proto={LOG_PROTO}" in cc_src and re.search(r"^LOG_PROTO = 2", cc_src, re.M))
check("客户端两个新回报 handler 都在",
      '@sio.on("request_log_files")' in cc_src and '@sio.on("request_log_chunk")' in cc_src)


def _method_body(src, name):
    i = src.find(f"def {name}(")
    if i < 0:
        return ""
    lines = src[i:].splitlines(keepends=True)
    out = [lines[0]]
    for ln in lines[1:]:
        if ln.strip() and not ln[:1].isspace():
            break
        out.append(ln)
    return "".join(out)


on_log = _method_body(cc_src, "_on_request_log")
check("旧 request_log 回报前过了 clip_for_json（这是掉线的直接修法）",
      "clip_for_json" in on_log)
chunk_log = _method_body(cc_src, "_on_request_log_chunk")
check("按文件拉取的分片也过 clip_for_json（双重收口）",
      "clip_for_json" in chunk_log and '"log_chunk"' in chunk_log)
check("GUI 已换成新窗口（旧忙等实现已删）",
      "from log_manager_dialog import LogManagerDialog" in gui_src
      and "_collect_device_logs" not in gui_src
      and "_fetch_remote_logs" not in gui_src)


def _blank_docstrings(src: str) -> str:
    """把三引号块置空：判据只吃可执行代码，别被文档字符串里的反面例子误伤。"""
    return re.sub(r'"""(?:.|\n)*?"""', '""', src)


def _cjk_string_literals(src: str):
    """收集源码里所有含中文的字符串字面量（= 界面上真会显示的那批文案）。

    文档字符串不算 UI 文案（它天然会引用反面例子），这里按 ast 的 docstring 位点排除。
    """
    import ast
    tree = ast.parse(src)
    doc_nodes = set()
    for node in ast.walk(tree):
        if isinstance(node, (ast.Module, ast.ClassDef, ast.FunctionDef, ast.AsyncFunctionDef)):
            body = getattr(node, "body", None) or []
            if body and isinstance(body[0], ast.Expr) \
                    and isinstance(body[0].value, ast.Constant) \
                    and isinstance(body[0].value.value, str):
                doc_nodes.add(id(body[0].value))
    out = []
    for node in ast.walk(tree):
        if isinstance(node, ast.Constant) and isinstance(node.value, str) \
                and id(node) not in doc_nodes \
                and re.search(r"[\u4e00-\u9fff]", node.value):
            out.append(node.value)
    return out


check("新窗口模块不再 processEvents 忙等（改为 QTimer 消费队列）",
      "processEvents" not in _blank_docstrings(dlg_src) and "QTimer" in dlg_src)
check("新窗口有「刷新文件列表 / 拉取选中 / 停止 / 另存为」四个入口",
      all(s in dlg_src for s in ("刷新文件列表", "拉取选中文件", "⏹ 停止", "另存为")))
check("新窗口把本机日志走本地读（不绕云端）",
      'kind == "self"' in dlg_src and "daily_log.list_log_files(self._log_dir)" in dlg_src)
bad_star = [s for s in _cjk_string_literals(dlg_src) if "**" in s]
check("新窗口的中文文案没有 markdown 星号（硬规矩 8）", not bad_star, str(bad_star[:2]))

print()
print("结论:", "全部通过" if ok_all else "有失败项")
sys.exit(0 if ok_all else 1)
