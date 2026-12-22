# -*- coding: utf-8 -*-
"""验收 · 云端地址守卫 + 配置备份恢复 + 运行标记（2026-12-02 现场）

事故形状（成员B那台 DESKTOP-REDACTED）：
  19:44 打完一单后进程非正常结束（日志里没有退出清理），print_config.json 被外部
  截成 0 字节 → 下一次启动 load() 退回出厂默认值 → 云端地址变成模板占位值
  https://your-server.com → 客户端对着不存在的域名反复重连，报「自签证书」SSL 错误，
  界面上只显示「已保存」，看不出这是个假地址。

本脚本钉住三件事：
  ① 云端地址体检：空值/占位值/协议不对必须被识别出来（保存时据此拒收）；
  ② 配置落盘留 .bak，主文件被写坏时先回退到上一份可用配置，而不是整体退回默认；
  ③ 运行标记：上次没正常退出时，下一次启动能拿到「上一次的标记」。
"""
import ast
import glob
import io
import json
import os
import shutil
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)
os.chdir(LOCAL_TOOL)

import printer_config as pc                      # noqa: E402
import run_state                                 # noqa: E402
from printer_config import PrinterConfig         # noqa: E402

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if not cond:
        ok_all = False
    print(f"[{'PASS' if cond else 'FAIL'}] {name}" + (f"  -- {detail}" if detail else ""))


def read_text(path):
    with open(path, "r", encoding="utf-8") as f:
        return f.read()


def _func_src(text, name):
    """按 AST 取出某个函数的源码片段（找不到返回空串）。

    用结构而不是文案做判据：源码里的中文随时会改，函数名与调用顺序才是契约。
    """
    try:
        tree = ast.parse(text)
    except SyntaxError:
        return ""
    for node in ast.walk(tree):
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and node.name == name:
            return ast.get_source_segment(text, node) or ""
    return ""


TMP = tempfile.mkdtemp(prefix="hn_cfgguard_")
try:
    # ══════════════════════════════════════════════════════════════════
    print("=== 1. 云端 API 地址体检（保存时据此拒收）===")
    for bad in ("https://your-server.com", "http://your-server.com:8000",
                "wss://your-server.com", "", "   ", "https://"):
        problem = pc.cloud_url_problem(bad)
        check(f"拒收 {bad!r}", bool(problem), problem[:40])
    check("占位域名的提示里写清楚了 your-server.com",
          "your-server.com" in pc.cloud_url_problem("https://your-server.com"))
    check("协议不对被拒收", "不支持" in pc.cloud_url_problem("ftp://example.com"),
          pc.cloud_url_problem("ftp://example.com"))
    check("真实地址放行（https）", pc.cloud_url_problem("https://hn-space.cn") == "")
    check("真实地址放行（http+端口）", pc.cloud_url_problem("http://1.2.3.4:5000") == "")

    print("\n=== 2. 地址规范化与 WebSocket 推导 ===")
    check("裸域名补 https://", pc.normalize_cloud_api_url("hn-space.cn") == "https://hn-space.cn")
    check("去掉尾部斜杠",
          pc.normalize_cloud_api_url("https://hn-space.cn/") == "https://hn-space.cn")
    check("https ⇒ wss", pc.derive_ws_url("https://hn-space.cn") == "wss://hn-space.cn")
    check("http ⇒ ws", pc.derive_ws_url("http://1.2.3.4:5000") == "ws://1.2.3.4:5000")
    check("占位地址推导不出 ws", pc.derive_ws_url("https://your-server.com") == "")
    check("ws 留空 ⇒ 由 API 推导",
          pc.normalize_cloud_ws_url("", "https://hn-space.cn") == "wss://hn-space.cn")
    check("ws 是占位值 ⇒ 由 API 推导（现场就是 ws 也停在占位值）",
          pc.normalize_cloud_ws_url("wss://your-server.com", "https://hn-space.cn")
          == "wss://hn-space.cn")
    check("ws 写成 https:// ⇒ 换回 wss://",
          pc.normalize_cloud_ws_url("https://hn-space.cn") == "wss://hn-space.cn")
    check("合法 ws 原样保留", pc.normalize_cloud_ws_url("ws://1.2.3.4:5000") == "ws://1.2.3.4:5000")

    # ══════════════════════════════════════════════════════════════════
    print("\n=== 3. 配置落盘留 .bak，被写坏时从备份恢复 ===")
    d3 = os.path.join(TMP, "recover")
    os.makedirs(d3, exist_ok=True)
    p3 = os.path.join(d3, "print_config.json")
    cfg = PrinterConfig()
    cfg.printer_name = "HP LaserJet Test"
    cfg.simplex_price = 0.42
    cfg.cloud_api_url = "https://hn-space.cn"
    cfg.cloud_ws_url = "wss://hn-space.cn"
    cfg.save(p3)

    bak3 = pc.config_backup_path(p3)
    check("save() 之后 .bak 存在", os.path.exists(bak3))
    check(".bak 与主文件内容一致（首次保存即建立基线）",
          json.loads(read_text(bak3)) == json.loads(read_text(p3)))
    check(".bak 里没有残留 .baktmp 临时文件",
          not glob.glob(os.path.join(d3, "*.baktmp")))

    # 现场形状：主文件被外部截成 0 字节
    with open(p3, "w", encoding="utf-8"):
        pass
    try:
        pc.CONFIG_LOAD_ERRORS.clear()
    except Exception:
        pass
    cfg2 = PrinterConfig.load(p3)
    check("0 字节配置不崩、不是默认值（从 .bak 恢复）", cfg2.printer_name == "HP LaserJet Test",
          repr(cfg2.printer_name))
    check("恢复后价格还在", abs(cfg2.simplex_price - 0.42) < 1e-9, f"{cfg2.simplex_price}")
    check("恢复后云端地址还在（正是现场丢掉的那样东西）",
          cfg2.cloud_api_url == "https://hn-space.cn", repr(cfg2.cloud_api_url))
    check("恢复后 ws 地址还在", cfg2.cloud_ws_url == "wss://hn-space.cn", repr(cfg2.cloud_ws_url))
    check("坏文件仍另存为 .corrupt-*（排查用，不静默丢）",
          len(glob.glob(p3 + ".corrupt-*")) == 1, str(os.listdir(d3)))
    check("恢复后主文件被重建成合法 JSON",
          json.loads(read_text(p3)).get("printer_name") == "HP LaserJet Test")
    check("给界面留的说明写的是「已从备份恢复」",
          any("已从备份恢复" in n for n in pc.CONFIG_LOAD_ERRORS),
          str(pc.CONFIG_LOAD_ERRORS[:1]))

    print("\n--- 3b. 没有备份 / 备份也坏 ⇒ 退回默认（不能崩）---")
    d3b = os.path.join(TMP, "nobak")
    os.makedirs(d3b, exist_ok=True)
    p3b = os.path.join(d3b, "print_config.json")
    with open(p3b, "w", encoding="utf-8") as f:
        f.write('{"printer_name": "坏掉的配置", ')
    pc.CONFIG_LOAD_ERRORS.clear()
    cfg3 = PrinterConfig.load(p3b)
    check("无 .bak 时退回默认配置", cfg3.printer_name == "", repr(cfg3.printer_name))
    check("无 .bak 时说明写的是「已改用默认配置」",
          any("已改用默认配置" in n for n in pc.CONFIG_LOAD_ERRORS),
          str(pc.CONFIG_LOAD_ERRORS[:1]))

    d3c = os.path.join(TMP, "badbak")
    os.makedirs(d3c, exist_ok=True)
    p3c = os.path.join(d3c, "print_config.json")
    PrinterConfig().save(p3c)
    with open(p3c, "w", encoding="utf-8") as f:
        f.write("{坏的")
    with open(pc.config_backup_path(p3c), "w", encoding="utf-8") as f:
        f.write("[1, 2, 3]")     # 备份本身是数组（结构不对）
    cfg4 = PrinterConfig.load(p3c)
    check("备份结构不对 ⇒ 仍退回默认而不是抛异常", isinstance(cfg4, PrinterConfig))

    print("\n--- 3c. 备份带节流：连续保存不反复复制 ---")
    d3d = os.path.join(TMP, "throttle")
    os.makedirs(d3d, exist_ok=True)
    p3d = os.path.join(d3d, "print_config.json")
    c1 = PrinterConfig()
    c1.printer_name = "第一版"
    c1.save(p3d)
    bakd = pc.config_backup_path(p3d)
    before = os.path.getmtime(bakd)
    c1.printer_name = "第二版"
    c1.save(p3d)
    check("10 分钟内二次保存不重写 .bak（节流）", os.path.getmtime(bakd) == before)
    check("主文件已更新到第二版",
          json.loads(read_text(p3d)).get("printer_name") == "第二版")
    check(".bak 仍是上一版（回退的正是「上一份可用配置」）",
          json.loads(read_text(bakd)).get("printer_name") == "第一版")

    # ══════════════════════════════════════════════════════════════════
    print("\n=== 4. 运行标记：上次没正常退出能被发现 ===")
    d4 = os.path.join(TMP, "runstate")
    os.makedirs(d4, exist_ok=True)
    check("首次启动没有上一次的标记", run_state.begin_run(d4) is None)
    marker = run_state.marker_path(d4)
    check("启动后标记文件存在", os.path.exists(marker))
    payload = json.loads(read_text(marker))
    check("标记里记了 pid / 启动时间",
          payload.get("pid") == os.getpid() and bool(payload.get("started_at")),
          str(payload))
    prev = run_state.begin_run(d4)
    check("异常退出后再启动：能拿到上一次的标记", isinstance(prev, dict)
          and prev.get("pid") == os.getpid(), str(prev))
    run_state.end_run(d4)
    check("正常退出删掉标记", not os.path.exists(marker))
    check("正常退出后再启动：没有标记可报", run_state.begin_run(d4) is None)
    with open(marker, "w", encoding="utf-8") as f:
        f.write("{读不出")
    check("标记本身读不出 ⇒ 也算异常退出（不能静默）", bool(run_state.read_marker(d4)))
    run_state.end_run(d4)
    run_state.end_run(d4)     # 再删一次不抛

    # ══════════════════════════════════════════════════════════════════
    # 判据一律认结构（AST / 标识符顺序），不拿中文文案当契约 ——
    # verify_guard_quality.py 的棘轮只许降：比对源码中文文案的判据不得新增。
    print("\n=== 5. 源码接线：三处接入点都还在 ===")
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    from _source_loader import read_gui_tree_text  # noqa: E402
    gui_src = read_gui_tree_text()
    main_src = read_text(os.path.join(LOCAL_TOOL, "main.py"))
    cfg_src = read_text(os.path.join(LOCAL_TOOL, "printer_config.py"))

    page = _func_src(gui_src, "_apply_cloud_settings")
    check("_apply_cloud_settings 找到了（AST）", bool(page), "AST 里没有这个函数")
    check("保存前先过地址体检、再写 cloud_enabled",
          "cloud_url_problem(" in page and
          page.index("cloud_url_problem(") < page.index("self._config.cloud_enabled = "),
          "体检必须排在启用开关写入之前")
    check("地址不可用时提前 return False 且先做规范化",
          "return False" in page and
          "normalize_cloud_api_url(" in page and "normalize_cloud_ws_url(" in page)
    check("输入框下方的即时提示已接 textChanged",
          "_refresh_api_warn" in gui_src and
          "textChanged.connect(self._refresh_api_warn)" in gui_src)
    _notify = _func_src(gui_src, "_check_config_load_errors")
    check("配置异常弹窗有「从备份恢复 / 退回默认」两条分支",
          _notify.count("QMessageBox.warning") >= 2 and "_recovered" in _notify)
    check("启动时写运行标记", "from run_state import begin_run" in main_src)
    check("正常退出清运行标记", "from run_state import end_run" in gui_src)
    check("load 里先试 .bak 再退回默认", "_load_config_backup" in cfg_src)
    _init = _func_src(gui_src, "_init_cloud_client")
    check("地址不可用时启动阶段就不建 CloudClient（不再对占位域名反复 SSL）",
          bool(_init) and "cloud_url_problem(" in _init and
          _init.index("cloud_url_problem(") < _init.index("CloudClient("),
          "体检必须排在 CloudClient( 之前")
finally:
    shutil.rmtree(TMP, ignore_errors=True)

print("\n" + ("全部通过" if ok_all else "存在失败项"))
sys.exit(0 if ok_all else 1)
