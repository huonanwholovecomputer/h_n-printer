# -*- coding: utf-8 -*-
"""钉住「云端字体库」的名字匹配与上报过滤（2026-11-29 设计稿 4.1 / 4.2）。

本脚本只跑纯函数，不联网、不打开窗口、不出纸：
  ① 别名：华文行楷 ⟷ STXingkai（_ALIAS 的真实映射）必须命中同一个云端字体；
  ② NFKC 折叠：全角 ＳＴＨｕｐｏ 折成 sthupo，再经 _ALIAS 折成「华文琥珀」；
  ③ 冒充：ArialMT 在云端是 status=mismatch（实为 Bitstream Vera Sans），
     **永远 installable=False** —— 这条要是变绿，用户就会把冒充文件装进字体目录；
  ④ 子集：230 字形的 TimesNewRomanPSMT 是 subset，**永远 installable=False**；
  ⑤ 上报前过滤：黑体;黑体 不建需求、Aptos 记 exempt、主题引用/匿名资源名跳过；
  ⑥ 去字重尾缀：思源黑体 Bold 在「思源黑体」存在时算命中；
  ⑦ 云端没有 → missing；清单里已有 available 需求（带 font_id）要能回填。

判定：全部通过退出码 0；任何一条不成立打印 FAILED 并退出码 1。
"""
from __future__ import annotations

import io
import os
import sys
import tempfile

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace",
                              line_buffering=True)

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
LOCAL_TOOL = os.path.join(REPO, "local_print_tool")
sys.path.insert(0, LOCAL_TOOL)

_SANDBOX = tempfile.mkdtemp(prefix="hn_font_cloud_match_")
os.environ["APPDATA"] = _SANDBOX
os.environ.setdefault("QT_QPA_PLATFORM", "offscreen")

import font_check  # noqa: E402
import font_cloud  # noqa: E402

FAILED: list[str] = []
PASSED = 0


def check(name: str, cond: bool, detail: str = "") -> None:
    global PASSED
    if cond:
        PASSED += 1
    else:
        FAILED.append(name + (("  ← " + detail) if detail else ""))
        print("FAILED:", name, detail, flush=True)


def font(fid: str, family: str, *, aliases=None, status="ok", glyphs=0, size=1024) -> dict:
    return {"id": fid, "family": family, "full_name": family, "ps_name": family,
            "aliases": list(aliases or []), "status": status, "glyphs": glyphs,
            "size": size, "ext": ".ttf", "sha256": "0" * 64, "license": "unknown"}


CATALOG = {
    "success": True,
    "fonts": [
        font("f_kaiti", "华文行楷", aliases=["stxingkai", "华文行楷"], size=12 * 1024 * 1024),
        font("f_hupo", "华文琥珀", aliases=["sthupo"], size=20 * 1024 * 1024),
        font("f_arial", "Bitstream Vera Sans", aliases=["arialmt", "arial"],
             status="mismatch", size=300 * 1024),
        font("f_times", "TimesNewRomanPSMT", aliases=["timesnewromanpsmt"],
             status="subset", glyphs=230, size=48 * 1024),
        font("f_sy", "思源黑体", aliases=["sourcehansans"]),
    ],
    "wants": [
        {"key": "aptos", "raw": "Aptos", "status": "exempt", "font_id": ""},
        {"key": "等线", "raw": "等线", "status": "available", "font_id": "f_sy"},
        {"key": "方正书宋_gbk", "raw": "方正书宋_GBK", "status": "wanted", "font_id": ""},
    ],
    "counts": {"fonts": 5, "wants_open": 1, "holds": 0},
}


def match(*names):
    return {m["raw"]: m for m in font_cloud.match_names(list(names), CATALOG)}


# ① 中英别名命中同一云端字体（key 不同但都落到同一 font id）
ms = font_cloud.match_names(["华文行楷", "STXingkai", "stxingka"], CATALOG)
check("别名：三种写法都命中同一字体",
      len(ms) == 2 and all((x["font"] or {}).get("id") == "f_kaiti" for x in ms), str(ms))
check("别名：华文行楷命中",
      ms and ms[0]["status"] == font_cloud.AVAILABLE and ms[0]["installable"])
check("别名：大小写不敏感",
      font_cloud._key("STXingkai") == font_cloud._key("stxingkai"))

# ② 全角 NFKC 折叠：ＳＴＨｕｐｏ → sthupo → 华文琥珀
m = match("ＳＴＨｕｐｏ")
check("NFKC：全角 ＳＴＨｕｐｏ 命中华文琥珀",
      m["ＳＴＨｕｐｏ"]["status"] == font_cloud.AVAILABLE
      and (m["ＳＴＨｕｐｏ"]["font"] or {}).get("id") == "f_hupo", str(m))
check("NFKC：key 已被归一（不含全角）",
      font_cloud._key("ＳＴＨｕｐｏ") == font_cloud._key("STHupo"))

# ③ 冒充文件是 mismatch，且不可安装
m = match("ArialMT", "Arial")
check("冒充：ArialMT 判 mismatch",
      m["ArialMT"]["status"] == font_cloud.MISMATCH, str(m.get("ArialMT")))
check("冒充：mismatch 永远不可一键安装", not m["ArialMT"]["installable"])
check("冒充：理由写明实为哪个字体",
      "Bitstream Vera Sans" in m["ArialMT"]["reason"], m["ArialMT"]["reason"])
check("冒充：Arial 别名也不得变成可安装", not m["Arial"]["installable"])

# ④ 子集是 subset，且不可安装
m = match("TimesNewRomanPSMT")
check("子集：230 字形判 subset",
      m["TimesNewRomanPSMT"]["status"] == font_cloud.SUBSET, str(m.get("TimesNewRomanPSMT")))
check("子集：永远不可一键安装", not m["TimesNewRomanPSMT"]["installable"])
check("子集：理由写明字形数", "230" in m["TimesNewRomanPSMT"]["reason"],
      m["TimesNewRomanPSMT"]["reason"])

# ⑤ 上报前过滤
wants = font_check.wants_of(["黑体;黑体", "Aptos", "Aptos Display", "+mn-lt", "F1", "C2_0",
                             "zh-CN", "华文行楷",
                             "var(--typography-fontFamily-hea",
                             "var(--typography-fontFamily-bod"])
keys = [w["key"] for w in wants]
check("过滤：坏名「黑体;黑体」不建需求", all("黑体;黑体" not in k for k in keys), str(wants))
check("过滤：网页 CSS 变量名（var(--…)）不建需求",
      not any("var(--" in k or k.startswith("--") for k in keys), str(wants))
check("过滤：Aptos / Aptos Display 不建需求",
      not any(k == "aptos" or k.startswith("aptos") for k in keys), str(wants))
check("过滤：主题引用/匿名资源名/语言标签不建需求",
      not any(k in ("+mn-lt", "f1", "c2_0", "zh-cn") for k in keys), str(wants))
check("过滤：正常缺失名保留",
      any(w["key"] == "华文行楷" for w in wants), str(wants))

# ⑥ 去字重尾缀
m = match("思源黑体 Bold", "思源黑体 Light")
check("字重：思源黑体 Bold 命中思源黑体",
      m["思源黑体 Bold"]["status"] == font_cloud.AVAILABLE
      and (m["思源黑体 Bold"]["font"] or {}).get("id") == "f_sy", str(m))
check("字重：Light 也命中", (m["思源黑体 Light"]["font"] or {}).get("id") == "f_sy")

# ⑦ missing 与 wants 回填
m = match("方正书宋_GBK", "不存在的字体")
check("缺失：云端没有 → missing", m["不存在的字体"]["status"] == font_cloud.MISSING)
check("缺失：已上报的 wanted 仍有 missing 状态",
      m["方正书宋_GBK"]["status"] == font_cloud.MISSING
      and "已上报" in m["方正书宋_GBK"]["reason"], str(m.get("方正书宋_GBK")))
m = match("等线")
check("回填：wants 里 available+font_id 能回填字体",
      m["等线"]["status"] == font_cloud.AVAILABLE
      and (m["等线"]["font"] or {}).get("id") == "f_sy", str(m.get("等线")))
m = match("Aptos")
check("豁免：云端 wants 标 exempt → exempt 且不可装",
      m["Aptos"]["status"] == font_cloud.EXEMPT and not m["Aptos"]["installable"],
      str(m.get("Aptos")))

# 去重与顺序
ms = font_cloud.match_names(["华文行楷", "华文行楷", "STXingkai"], CATALOG)
check("去重：同一 key 只输出一次", len(ms) == 2, str([x["raw"] for x in ms]))

print()
print("PASSED =", PASSED, " FAILED =", len(FAILED))
if FAILED:
    for f in FAILED:
        print(" -", f)
    sys.exit(1)
sys.exit(0)
