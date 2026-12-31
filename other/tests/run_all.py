#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""run_all.py — HN 打印系统 验收套件聚合 runner

背景（2026-10 审查报告 根因 7）：全仓库零 CI、零聚合 runner，40 个验收脚本靠
"口口相传"执行 —— 这是"假保护能长期存活"的机制原因。本脚本把全套串起来，
让每一次改动都能"改前绿、改后绿"。

用法：
    python other/tests/run_all.py                # 跑全部"可在本机跑"的脚本（默认）
    python other/tests/run_all.py --all          # 连"必须换环境跑"的也一起跑（会大量失败，仅排查用）
    python other/tests/run_all.py --only duplex  # 只跑文件名含 duplex 的
    python other/tests/run_all.py -v             # 打印每个脚本的完整输出
    python other/tests/run_all.py --timeout 300  # 单脚本超时秒数（默认 150）
    python other/tests/run_all.py --strict       # 把「已知预期红」也按失败计

退出码：全部通过 = 0；有任何 FAIL/TIMEOUT = 1。
「已知预期红」（RED*）＝ 源码已改但产物待重建的过渡状态（见 EXPECTED_RED），
不计失败，但会打印解除条件；脚本一旦转绿也会提示把该条删掉，防止长期掩盖真回归。
"""
from __future__ import annotations

import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent.parent
TESTS = ROOT / "other" / "tests"

# 控制台编码不一定是 UTF-8（GBK 装不下 ¥ / ❌ 这类字符）：打印失败摘要时别让 runner 自己
# 崩在 UnicodeEncodeError 上 —— 那会把后面所有脚本的结果一并吞掉，看起来像"只跑了一半"。
try:
    sys.stdout.reconfigure(errors="replace")
    sys.stderr.reconfigure(errors="replace")
except (AttributeError, ValueError):   # 老解释器 / 被重定向成不可配置对象
    pass

# 「必须换环境跑」的脚本：默认跳过并打印原因（不计入失败）。
# 判据来自脚本自身的 docstring（在服务器上跑 / 需后端依赖 / 需真实浏览器 / 需联网）。
ENV_REQUIRED: dict[str, str] = {
    "verify_deploy_smoke.py": "需在生产服务器上跑（线上冒烟）",
    "verify_http_heartbeat_channel.py": "需在服务器上跑（导入真实 app）",
    "verify_gthread_websocket.py": "需后端依赖环境（本机起独立小应用 5099）",
    "verify_apk_published.py": "需联网比对线上清单与 APK",
    "verify_xlsx_worksheet_real_com.py": "需本机装 Excel 真引擎（起独立 Excel 实例导 PDF，约 30 秒；"
                                         "--all 或直接 python 可跑）",
    "verify_ppt_real_com.py": "需本机装 PowerPoint 或 WPS 演示（起独立实例导讲义 PDF，约 20 秒；"
                              "--all 或直接 python 可跑）",
    # S2-12 容量压测全系列（约 7 分钟、起本地服务与 16 条长连接）：默认跳过，
    # 手动跑 `python other/tests/staging/99_run_all.py`（快速守门已由 verify_capacity_staging.py 覆盖）
    "99_run_all.py": "容量压测全系列（约 7 分钟），手动跑 other/tests/staging/99_run_all.py",
    # 2026-11-17 审计：下面几条曾被登记成"需 Playwright"，**实测直接 node 就 exit 0**（不需要
    # Playwright）—— 过期理由会让脚本被静默跳过，等于没有守卫，已全部删除登记。
    "verify_trend_hourly_render.mjs": "需 Playwright / 真实浏览器（--all 或直接 node 可跑）",
    "verify_order_table_columns.mjs": "需 Playwright / 真实浏览器（订单明细列宽只能靠真实布局量；"
                                      "同上，--all 或直接 node 可跑）",
    "verify_toast_above_tabbar.mjs": "需 Playwright / 真实浏览器（气泡与悬浮 tabBar 的真实几何只能靠"
                                     "真实布局量：注入 0/19/34/48px 安全区量矩形；--all 或直接 node 可跑）",
    "verify_me_layout_render.mjs": "需 Playwright / 真实浏览器（「我」页首屏到底能看到什么、区块谁先谁后"
                                   "只能靠真实渲染量：桩后端 + 真实 www/，并同时渲染 git HEAD 的旧版作对照；"
                                   "--all 或直接 node 可跑）",
    "verify_myfile_detail_render.mjs": "需 Playwright / 真实浏览器（「我的文件」点行展开后的行高变化、"
                                       "1024 预览图是否真解码、详情有没有横向溢出，只能靠真实布局量："
                                       "桩后端 + 真实 www/；--all 或直接 node 可跑）",
    "verify_order_status_edit_render.mjs": "需 Playwright / 真实浏览器（订单状态订正的解锁弹窗、"
                                          "箭头渲染与订正后 KPI 变化只能靠真实渲染 + 真实 Web Crypto 校验；"
                                          "桩后端 + 真实 settlement.html；--all 或直接 node 可跑）",
    "verify_order_status_edit_adversarial.mjs": "需 Playwright / 真实浏览器（同一功能的对抗式 UI 探针："
                                                "控制台绕过、本地模式跨库 id、零请求判据的变异自证；"
                                                "桩后端 + 真实 settlement.html；--all 或直接 node 可跑）",
    # 2026-11-04 现场：中文输入法打不进订单搜索框 —— 组字期间不许重绘，只能靠真实 DOM
    # 派发 compositionstart/end + input 才验证得了（静态 grep 看不出输入框有没有被换掉）。
    "verify_settlement_search_ime.mjs": "需 Playwright / 真实浏览器（输入法组字期间搜索框会不会被重绘"
                                        "换掉，只能靠真实 DOM 事件 + 节点同一性判定；"
                                        "桩后端 + 真实 settlement.html；--all 或直接 node 可跑）",
    "verify_finance_setup_merge_render.mjs": "需 Playwright / 真实浏览器（「首次设置按钮常驻」与"
                                            "「未解锁就弹合并且必定 403」两处 UI 逻辑只能靠真实渲染量："
                                            "桩后端 + 真实 settlement.html，并渲染 HEAD 旧版作反向自证；"
                                            "--all 或直接 node 可跑）",
    # v7.6「🖨️ 打印机折旧」标签页：标签切换/锁定态只读/解锁后出现下拉/改价格后每页成本重算
    # 全是渲染结果，静态 grep 只能证明"代码里写了"。
    "verify_printers_tab_ui.mjs": "需 Playwright / 真实浏览器（打印机折旧页的标签切换、锁定态只读、"
                                  "解锁后出现下拉、改价格后每页成本立即重算都是渲染结果；"
                                  "桩后端 + 真实 settlement.html；--all 或直接 node 可跑）",
    # v7.7 累计实测寿命：累计读数要拉区间订单、报废结算要弹窗预览、写回后历史月份折旧要立刻回溯
    # —— 全是渲染 + 异步结果，静态 grep 覆盖不到。
    "verify_printer_life_mode_ui.mjs": "需 Playwright / 真实浏览器（累计读数 / 报废结算弹窗 / 写回后台账 + "
                                       "云端配置落盘 / 历史月份回溯折旧都是渲染与异步结果；"
                                       "桩后端 + 真实 settlement.html；--all 或直接 node 可跑）",
    # v7.8：改子项得分后「总分」是否当场重算，本质是「渲染后有没有再读数据」——
    # 还要证明不是靠整表重绘刷出来的（节点不被重建、录入不失焦），只能真实浏览器量。
    "verify_score_total_live.mjs": "需 Playwright / 真实浏览器（改分后同一帧内总分是否重算、"
                                   "徽标/输入框节点是否被重建只能靠真实渲染与真实 change 事件量；"
                                   "桩后端 + 真实 settlement.html，含变异自证；--all 或直接 node 可跑）",
    # v7.9：长期耗材「选类型才多出数量列」「填数量后单价提示」「购买月不再整笔计入」
    # 全是渲染结果；还要证明摊销按真实订单用量（购买日之前不算）算出来。
    "verify_consumable_amortization_ui.mjs": "需 Playwright / 真实浏览器（类型选择后多出的数量列、"
                                             "单价提示、采购支出 KPI 从整笔变摊销、摊销区块用量都是渲染结果；"
                                             "桩后端 + 真实 settlement.html，含变异自证；--all 或直接 node 可跑）",
}

# 非验收脚本（工具/选型/测量），不参与 PASS 计数
NOT_A_TEST = {"_pick_js_rounding.py"}

# 「已知预期红」：**不是**回归，而是"源码已改、产物待重建"的过渡状态。
# 判据必须是具体断言 + 明确的解除条件；脚本一旦转绿会提示删除本条，
# 以免长期掩盖真回归。`--strict` 下仍按失败计。
# 2026-10-16：APK 已重打为 1.1.32（versionCode 33）并通过 verify_apk_release.py ⇒
# 原先 verify_apk_release.py 那条过渡项**已删除**（留着会长期掩盖真回归）。
# 2026-10-16（D5 批次）：又改了 www/updater.js（更新锁三路解锁）+ app.js/print.js（请求超时）
# ⇒ 再次登记过渡项；**同日已重打 1.1.33（versionCode 34）并发布**，该项随即删除（守卫已转绿）。
# 2026-10（无障碍 × 双面拦截放开）：改了 www/print.js + www/app.js + www/styles.css（去掉移动端
# 「双面 × 无人值守」拦截）⇒ APK 内 web 资源与 www/ 暂时不一致。**2026-10-16 已重打 1.1.34
# （versionCode 35）并通过 verify_apk_release.py + verify_apk_published.py ⇒ 该项已删除**。
# 2026-10（攒批模式远程开关）：又改了 www/app.js + www/styles.css（设备列表的攒批状态徽标与
# 远程开关）⇒ 登记过渡项；**2026-10-16 已重打 1.1.35（versionCode 36），verify_apk_release
# 与 verify_apk_published 均转绿 ⇒ 该项已删除**。
# 2026-10（攒批只对「需人工翻纸」的机型）：再改 www/app.js（徽标/开关只对 auto_duplex === false
# 的设备渲染）⇒ 登记过渡项；**同日已重打 1.1.36（versionCode 37）并通过 verify_apk_release.py +
# verify_apk_published.py（线上清单/大小/md5 全部一致）⇒ 该项已删除**。
# 2026-10（移动端详细明细：优先级附加价 0 → 整行不显示）：改了 www/print.js（小程序
#   pages/index/index.js 同源改动不参与 APK 校验）⇒ 登记过渡项；**2026-10-17 已重打
#   1.1.38（versionCode 39）并通过 verify_apk_release.py + verify_apk_published.py
#   （线上清单/大小/md5 全部一致）⇒ 该项已删除**。
# 2026-10-17（通知气泡被悬浮 tabBar 盖住）：改了 www/styles.css#toast（底距补上
#   --safe-bottom，见 other/tests/verify_toast_above_tabbar.mjs）⇒ 登记过渡项；
#   **同日已重打 1.1.39（versionCode 40）并通过 verify_apk_release.py +
#   verify_apk_published.py（线上清单/大小/md5 全部一致）⇒ 该项已删除**。
# 2026-10-17（移动端「我」页内容布局重排）：改了 www/index.html（个人区前置：身份卡 → 许可 →
#   我的打印任务 → 账号绑定/检查更新 → 管理区；见 other/tests/verify_me_layout_order.py 与
#   other/tests/verify_me_layout_render.mjs）⇒ 登记过渡项；**同日已重打 1.1.40（versionCode 41）并通过
#   verify_apk_release.py + verify_apk_version_manifest.py + verify_apk_published.py
#   （线上清单/大小/md5 全部一致）⇒ 该项已删除**。
# 2026-10-21（范围输入框"输入中页数返回"→ 输入框与页数选择器重叠）：改了
#   www/print.js（收起输入区前先 blur 焦点，对齐小程序 pages/index/index.js 的
#   _blurRangeInputs；见 other/tests/verify_range_input_focus_blur.js）⇒ 登记过渡项；
#   **同日已重打 1.1.42（versionCode 43）并通过 verify_apk_release.py +
#   verify_apk_version_manifest.py + verify_apk_published.py ⇒ 该项已删除**。
# 2026-10-23（S1-09 客户端韧性）：改了 www/{app,me,print,updater}.js（全量请求超时 /
#   轮询自调度+1.5×退避 / 更新链打开下载页）⇒ 登记过渡项；**同日已重打 1.1.43
#   （versionCode 44）并通过 verify_apk_release.py + verify_apk_version_manifest.py +
#   verify_apk_published.py（线上清单/大小/md5 全部一致）⇒ 该项已删除**。
# 2026-10-24（S2-08 隐私告知 + 「我的文件」）曾登记过一条 `verify_apk_release.py` 过渡项：
#   改了 www/{index.html,print.js,me.js,styles.css} 后 APK 内 web 资源与 www/ 不再逐字节一致。
#   **已解除**：APK **1.1.44** 已于当日构建并发布（md5 1608cff4570ab4b672824f15b34d5ec2，公网下载自检全绿），
#   `verify_apk_release.py` 转绿 ⇒ 按「产物重建后必须删条」的约定删除。
# 2026-10-26（「我」页价格复制气泡 + 云端 Word 引擎远程开关）：改了
#   www/{app,me}.js 与 www/styles.css ⇒ APK 内 web 资源与 www/ 不再逐字节一致
#   （app.js / me.js / styles.css）。**已解除**：APK **1.1.47**（versionCode 48，
#   md5 befe7d0928855fd122756743633d26bf）已重打并发布，verify_apk_release.py /
#   verify_apk_version_manifest.py / verify_apk_published.py 三件套全绿 ⇒ 按约定删除本条。
#   （同批还删掉了云端 Word 引擎的「☁ LO / ☁ Word」设备开关 —— 小程序/APP 侧一并清理。）
# 2026-11-23（本地单缩略图回传云端：移动端详情卡能翻页预览）：改了
#   www/{me.js,styles.css} 与小程序侧多处。**已解除**：APK **1.1.73**（versionCode 74，
#   md5 cbda30e806b9f3b80f4d0a9c3abaf5c7）已按 build-release-apk.ps1 重打并发布（日志含
#   「Copying web assets from www」），verify_apk_release.py / verify_apk_version_manifest.py /
#   verify_apk_published.py 三件套全绿 ⇒ 按约定删除本条。
# 2026-11-30（云端字体库 P2 移动端只读页）：新增 www/fonts.js，并改了
#   www/{app.js,index.html,styles.css} ⇒ APK 内 web 资源与 www/ 不再逐字节一致。
#   **已解除**：APK **1.1.77**（versionCode 78，md5 a2449e170a23a49ad380d990d559637c）
#   已按 build-release-apk.ps1 重打（日志含「Copying web assets from www」），
#   verify_apk_release.py 转绿 ⇒ 按约定删条。
# 2026-12-29（移动端视觉微调 + CSP frame-ancestors 清理 + 攒批禁用文案精准化）：改了
#   www/{app.js,index.html,styles.css} ⇒ 与旧 APK 暂时不一致。**已解除**：APK **1.1.81**
#   （versionCode 82，md5 2bc2dde5ec128841b482f7c96005b08c）已按 build-release-apk.ps1
#   重打（日志含「Copying web assets from www」），verify_apk_release.py 转绿 ⇒ 按约定删除本条。
EXPECTED_RED: dict[str, str] = {}

PY_EXTS = {".py"}
JS_EXTS = {".js", ".mjs"}


def discover() -> list[Path]:
    found: list[Path] = []
    for pattern in ("*.py", "*.js", "*.mjs"):
        found.extend(TESTS.glob(pattern))
        found.extend((TESTS / "audit_2026_12").glob(pattern))
        found.extend((TESTS / "staging").glob("99_run_all.py"))
    out = []
    for p in sorted(set(found)):
        name = p.name
        if name.startswith("_") or name == Path(__file__).name:
            continue
        if name in NOT_A_TEST:
            continue
        if p.parent.name == "__pycache__":
            continue
        out.append(p)
    return out


def find_node() -> str | None:
    node = shutil.which("node")
    if node:
        return node
    for cand in (
        r"C:\Users\Administrator\.workbuddy\binaries\node\versions\22.22.2-6\node.exe",
        r"C:\Program Files\nodejs\node.exe",
        "/usr/bin/node",
    ):
        if os.path.exists(cand):
            return cand
    return None


def run_one(path: Path, node: str | None, timeout: int) -> tuple[str, str, float]:
    """返回 (status, output, seconds)。status ∈ OK/FAIL/TIMEOUT/SKIP/ERROR。"""
    ext = path.suffix.lower()
    if ext in JS_EXTS:
        if not node:
            # 69 个 JS 守卫靠 node 跑；缺 node 时若记 SKIP，整套会以"全绿"收场而实际什么都没验。
            return "ERROR", "未找到 node：JS 验收脚本无法运行（环境缺陷，不是跳过）", 0.0
        cmd = [node, str(path)]
    elif ext in PY_EXTS:
        cmd = [sys.executable, str(path)]
    else:
        return "SKIP", f"未知扩展名 {ext}", 0.0

    env = os.environ.copy()
    # 2026-12-31 现场：JS/MJS 验收脚本里有 execFileSync('python', ...) 这类子进程调用
    # （verify_dark_rail_contrast.mjs 用 PIL 取渲染像素即为一例）。若 PATH 上第一个 python
    # 不是本 runner 的解释器，整套跑时会静默落到别的版本（缺 Pillow 等依赖）⇒ 偶发 FAIL，
    # 单独复跑又因终端 PATH 不同而转绿。把当前解释器目录前置到子进程 PATH，保证
    # 「runner → 验收脚本 → 脚本内子进程」全程同一个 python。
    py_dir = str(Path(sys.executable).resolve().parent)
    old_path = env.get("PATH", "")
    parts = [p for p in old_path.split(os.pathsep) if p and p != py_dir]
    env["PATH"] = os.pathsep.join([py_dir] + parts)
    # 统一 UTF-8：脚本里的 emoji/中文断言在 GBK 控制台会直接崩（见审查报告根因 4）
    env["PYTHONIOENCODING"] = "utf-8"
    env["PYTHONUTF8"] = "1"
    # 批处理标记：交互式验收脚本（verify_stack_list_virtual.py）据此强制走 --auto，
    # 否则它继承终端 stdin 会停在 input() 上，把整个套件拖到超时。
    env["HN_ACCEPTANCE_BATCH"] = "1"
    # 2026-10-24 现场事故：测试构造 MainWindow → 引擎探测 Dispatch("Word.Application")
    # 并 Quit，把用户正在编辑的 Word 关掉。验收套件里强制关闭 Office 引擎探测
    # （探测本身也不再碰 COM，这是第二道闸门）；需要真引擎的脚本自行覆盖该变量。
    env.setdefault("HN_NO_ENGINE_PROBE", "1")
    # 2026-11-23 现场事故：某个进程在本机把店主的云端 device token 轮换了两次，正在跑的
    # 客户端手里还是旧 token ⇒ WS 握手连续 403、整机掉线（见 cloud_client._recover_dead_device_token）。
    # 「签发/轮换本机 token」是有副作用的写操作（服务端立刻作废旧 token），验收套件一律禁止：
    # 任何脚本（含将来新写的）都不可能在跑测试时动到生产上的设备凭据。
    env.setdefault("HN_NO_DEVICE_TOKEN_ROTATE", "1")

    t0 = time.time()
    try:
        proc = subprocess.run(
            cmd,
            cwd=str(ROOT),
            env=env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout,
        )
    except subprocess.TimeoutExpired as e:
        out = (e.stdout or "") + (e.stderr or "")
        if isinstance(out, bytes):
            out = out.decode("utf-8", "replace")
        return "TIMEOUT", out, time.time() - t0
    except Exception as e:  # noqa: BLE001
        return "ERROR", f"{type(e).__name__}: {e}", time.time() - t0

    out = (proc.stdout or "") + (proc.stderr or "")
    if proc.returncode == 0:
        # 脚本可以自己声明"本机环境不满足、这一轮没真的验过"：输出里带一行 [HN-SKIP] 原因。
        # 这类脚本不算通过 —— 汇总里按 SKIP 计，且汇总行会写明跳过不等于通过。
        for ln in out.splitlines():
            if ln.startswith("[HN-SKIP]"):
                return "SKIP", ln[len("[HN-SKIP]"):].strip() or "环境不满足", time.time() - t0
        return "OK", out, time.time() - t0
    return "FAIL", out, time.time() - t0


def tail(text: str, lines: int = 25) -> str:
    ls = [ln for ln in text.splitlines() if ln.strip()]
    return "\n".join(ls[-lines:])


def main() -> int:
    ap = argparse.ArgumentParser(description="HN 打印系统 验收套件聚合 runner")
    ap.add_argument("--all", action="store_true", help="连必须换环境跑的脚本也一起跑")
    ap.add_argument("--only", default="", help="只跑文件名含该子串的脚本")
    ap.add_argument("-v", "--verbose", action="store_true", help="打印每个脚本的完整输出")
    ap.add_argument("--timeout", type=int, default=150, help="单脚本超时秒数（默认 150）")
    ap.add_argument("--strict", action="store_true",
                    help="把「已知预期红」（EXPECTED_RED）也按失败计")
    args = ap.parse_args()

    node = find_node()
    scripts = discover()
    if args.only:
        scripts = [p for p in scripts if args.only in p.name]

    results: list[tuple[Path, str, str, float]] = []
    total = len(scripts)
    print(f"HN 打印系统 · 验收套件聚合 runner  （共发现 {total} 个脚本）")
    print(f"  python : {sys.executable}")
    print(f"  node   : {node or '（未找到，JS 脚本将跳过）'}")
    print(f"  root   : {ROOT}")
    print("-" * 78)

    for i, path in enumerate(scripts, 1):
        rel = path.relative_to(ROOT).as_posix()
        if not args.all and path.name in ENV_REQUIRED:
            reason = ENV_REQUIRED[path.name]
            print(f"[{i:2d}/{total}] SKIP  {rel}  （{reason}）")
            results.append((path, "SKIP", reason, 0.0))
            continue

        status, out, secs = run_one(path, node, args.timeout)
        if path.name in EXPECTED_RED:
            if status == "OK":
                print(f"[{i:2d}/{total}] PASS  {rel}  ({secs:.1f}s)")
                print(f"        ⚠ 该脚本已在 EXPECTED_RED 名单里但已转绿 —— "
                      f"请从 other/tests/run_all.py 的 EXPECTED_RED 中删除本条（原因已过期）")
                results.append((path, "OK", out, secs))
            elif status == "FAIL" and not args.strict:
                print(f"[{i:2d}/{total}] RED*  {rel}  ({secs:.1f}s)  [已知预期红，非回归]")
                results.append((path, "RED*", out, secs))
            else:
                mark = {"OK": "PASS", "FAIL": "FAIL", "TIMEOUT": "TIME",
                        "SKIP": "SKIP", "ERROR": "ERR "}[status]
                print(f"[{i:2d}/{total}] {mark}  {rel}  ({secs:.1f}s)")
                results.append((path, status, out, secs))
            if args.verbose and out.strip():
                print("        " + tail(out).replace("\n", "\n        "))
            continue

        mark = {"OK": "PASS", "FAIL": "FAIL", "TIMEOUT": "TIME", "SKIP": "SKIP", "ERROR": "ERR "}[status]
        print(f"[{i:2d}/{total}] {mark}  {rel}  ({secs:.1f}s)")
        if args.verbose or status in ("FAIL", "TIMEOUT", "ERROR"):
            if out.strip():
                print("        " + tail(out).replace("\n", "\n        "))
        results.append((path, status, out, secs))

    # ── 汇总 ──
    ok = [r for r in results if r[1] == "OK"]
    skip = [r for r in results if r[1] == "SKIP"]
    red = [r for r in results if r[1] == "RED*"]
    bad = [r for r in results if r[1] in ("FAIL", "TIMEOUT", "ERROR")]

    print("-" * 78)
    print(f"结果：PASS {len(ok)} / {total}  "
          f"（SKIP {len(skip)}，已知预期红 {len(red)}，失败 {len(bad)}）"
          f"   用时 {sum(r[3] for r in results):.1f}s")
    if skip or red:
        print(f"      ⚠ 跳过 {len(skip)} 条、预期红 {len(red)} 条都**没有真的验过** —— "
              f"它们不是通过项，别把 PASS {len(ok)} 读成全绿。")
    if bad:
        print("\n未通过：")
        for path, status, _out, _s in bad:
            print(f"  [{status}] {path.relative_to(ROOT).as_posix()}")
    if red:
        print("\n已知预期红（源码已改、产物待重建 —— 不是回归，--strict 可强行按失败计）：")
        for path, _s, _out, _t in red:
            print(f"  {path.relative_to(ROOT).as_posix()}")
            print(f"      {EXPECTED_RED[path.name]}")
    if skip:
        print("\n已跳过（需换环境跑，--all 可强制包含）：")
        for path, _s, reason, _t in skip:
            print(f"  {path.relative_to(ROOT).as_posix()}  —— {reason}")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
