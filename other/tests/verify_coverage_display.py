# -*- coding: utf-8 -*-
"""墨量覆盖率「展示层」验收（2026-12-02 墨量计划 P3）。

覆盖：
  A. 后端订单详情（/api/order_detail 的 get_order_detail）下发订单级与文件级 coverage_*；
  B. 小程序（h_n_print/pages/user-orders）订单详情有「墨量覆盖率」行、文件行有条件显示；
  C. Android APP（android_app/www/me.js）同一口径；
  D. JS 文案函数的真实输出（node 里抠出来执行）：没测过 → —；有估算前缀 ~；均覆盖一位小数。

红/绿判定：任何一条 FAIL 退出码非 0。运行：
  PYTHONPATH= PYTHONIOENCODING=utf-8 PYTHONUTF8=1 python other/tests/verify_coverage_display.py
"""
import io
import json
import os
import re
import shutil
import subprocess
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
FAILS = []


def chk(name, cond, detail=""):
    if cond:
        print("  [PASS] %s" % name)
    else:
        print("  [FAIL] %s  %s" % (name, detail))
        FAILS.append(name)


def read(rel):
    path = os.path.join(ROOT, rel)
    with io.open(path, "r", encoding="utf-8") as f:
        return f.read()


APP = os.path.join("mobile_apps", "printer-backend")
MINI_JS = os.path.join("mobile_apps", "h_n_print", "pages", "user-orders", "user-orders.js")
MINI_WXML = os.path.join("mobile_apps", "h_n_print", "pages", "user-orders", "user-orders.wxml")
APP_JS = os.path.join("mobile_apps", "android_app", "www", "me.js")

print("=== A. 后端订单详情下发 coverage_* ===")
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from _source_loader import read_backend_tree_text  # noqa: E402
src = read_backend_tree_text()
# 只取 get_order_detail 函数体做闸门，避免误命中 revenue
m = re.search(r"def get_order_detail\(order_id\):.*?\n    conn\.close\(\)\n    return jsonify",
              src, re.S)
detail = m.group(0) if m else ""
chk("详情接口 SELECT 带 orders.coverage_*",
    "o.coverage_avg, o.coverage_equiv, o.coverage_pages, o.coverage_source" in detail)
chk("详情接口按 file_key 聚合 print_runs", "FROM print_runs WHERE order_id = ?" in detail
    and "GROUP BY file_key" in detail)
chk("文件行挂了四件套", all(k in detail for k in (
    "coverage_avg", "coverage_equiv", "coverage_pages", "coverage_estimated_pages")))
chk("订单级也挂了四件套 + 估算页", 'order["coverage_estimated_pages"] = cov_est_total' in detail)
chk("老单降级分支给零值（前端不判 undefined）",
    'order["coverage_pages"] = 0' in detail and 'order["coverage_source"] = ""' in detail)

print("=== B. 小程序订单详情 ===")
js = read(MINI_JS)
wxml = read(MINI_WXML)
chk("小程序有 _coverageLine 唯一实现", "function _coverageLine(avg, equiv, pages, estimated)" in js)
chk("文件行调用覆盖率文案", "f.coverageLine = _coverageLine(" in js)
chk("订单级调用覆盖率文案", "order.coverageLine = _coverageLine(" in js)
chk("小程序详情有「墨量覆盖率」行", "墨量覆盖率" in wxml and "{{item.coverageLine}}" in wxml)
chk("文件行只在有数据时显示（不把 — 塞进每行）",
    'wx:if="{{f.coverageLine && f.coverageLine !== \'—\'}}"' in wxml)

print("=== C. Android APP ===")
ajs = read(APP_JS)
chk("APP 有 coverageLineOf 同一口径", "function coverageLineOf(avg, equiv, pages, estimated)" in ajs)
chk("APP 文件行挂 coverageLine", "f.coverageLine = coverageLineOf(" in ajs)
chk("APP 订单级挂 coverageLine", "o.coverageLine = coverageLineOf(" in ajs)
chk("APP 详情渲染「墨量覆盖率」", "墨量覆盖率" in ajs and "o.coverageLine" in ajs)

print("=== D. JS 文案真实输出（node 执行抠出来的函数） ===")
node = shutil.which("node")
if not node:
    chk("node 可用（D 段跳过）", False, "找不到 node")
else:
    def extract(fn, text):
        m2 = re.search(r"function %s\([^)]*\)\s*\{" % re.escape(fn), text)
        if not m2:
            return ""
        i = text.index("{", m2.start())
        depth = 0
        for j in range(i, len(text)):
            c = text[j]
            if c == "{":
                depth += 1
            elif c == "}":
                depth -= 1
                if depth == 0:
                    return text[m2.start():j + 1]
        return ""

    snippet = extract("_coverageLine", js)
    asnip = extract("coverageLineOf", ajs)
    chk("能抠出小程序函数", bool(snippet))
    chk("能抠出 APP 函数", bool(asnip))
    cases = [
        ("没测过 → —", [0, 0, 0, 0], "—"),
        ("均覆盖 1 位小数", [9.14, 0, 10, 0], "覆盖率 9.1%"),
        ("带等效页", [9.14, 22.3, 10, 0], "覆盖率 9.1% · 等效 22.3 页"),
        ("有估算页前缀 ~", [9.14, 22.3, 10, 2], "覆盖率 ~9.1% · 等效 ~22.3 页"),
    ]
    prog = ("const cases=%s;"
            "for (const [n,args,exp] of cases){"
            " const got=f(...args); if(got!==exp){console.log('FAIL '+n+' got='+got);process.exit(1);} }"
            "console.log('OK');") % json.dumps([[c[0], c[1], c[2]] for c in cases])
    for label, fn, fname in (("小程序", snippet, "_coverageLine"),
                             ("APP", asnip, "coverageLineOf")):
        script = fn + "\nconst f = %s;\n" % fname + prog
        r = subprocess.run([node, "-e", script], capture_output=True, text=True,
                           encoding="utf-8", errors="replace")
        chk("%s 四种文案与预期一致" % label, r.returncode == 0 and "OK" in (r.stdout or ""),
            (r.stdout or "") + (r.stderr or ""))

print("")
if FAILS:
    print("FAIL：%d 项失败" % len(FAILS))
    for f in FAILS:
        print("  · " + f)
    sys.exit(1)
print("全部通过")
