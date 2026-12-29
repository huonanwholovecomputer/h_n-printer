# -*- coding: utf-8 -*-
"""验收 · 收支清算「关于」页的版本演进记录是否规范且跟得上（2026-12-29 改版）

被验对象：`local_print_tool/finance/settlement.html` 的 `ABOUT_STAGES` 与 `var APP_VER`。

判据：
  A. 结构与精炼度 ——
     - 解析 `ABOUT_STAGES` 阶段数组，每阶段含 period / range / title / summary / items；
     - 每条里程碑含 ver / date (YYYY-MM-DD) / tag (feat|acct|ux|fix) / title (≤24字) / desc (≤70字)；
     - 整体按版本严格倒序（最新在前），支持单版本 `v7.53` 与合并区间 `v7.48 – v7.49`；
     - 首条版本号（或区间上限）必须等于 `var APP_VER`。
  B. 覆盖 ——
     - `docs/收支清算与结算页.md` 里每个 `### v7.N` 小节的版本号都必须落在 `ABOUT_STAGES` 某条的版本或区间内。
  C. 反向自证 ——
     - 变异 1：删掉某条（v7.44）→ 覆盖判据当场转红；
     - 变异 2：把首条版本号改小为 v7.0 → 倒序 / 首条 == APP_VER 判据当场转红；
     - 变异 3：把某条 desc 拉长超过 70 字 → 精炼度判据当场转红；
     - 变异 4：文档单方面新增 v7.99 小节 → 覆盖判据当场转红。

用法：python other/tests/verify_settlement_about_log.py
exit 0 = 全部通过。
"""
import io
import os
import re
import sys

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace")

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
HTML = os.path.join(REPO, "local_print_tool", "finance", "settlement.html")
DOC = os.path.join(REPO, "docs", "收支清算与结算页.md")
VALID_TAGS = {"feat", "acct", "ux", "fix"}
MAX_TITLE_LEN = 24
MAX_DESC_LEN = 70
ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if cond:
        print(f"  [PASS] {name}")
    else:
        ok_all = False
        print(f"  [FAIL] {name}" + (f"  -- {detail}" if detail else ""))


def _ver_tuple(v: str):
    """'v7.26.0' -> (7, 26, 0)；两段如 'v7.26' 补齐 0 便于比较。"""
    parts = [int(x) for x in v.lstrip("v").split(".")]
    while len(parts) < 3:
        parts.append(0)
    return tuple(parts)


def _parse_ver_span(ver_str: str):
    """解析 'v7.53' -> ((7,53,0), (7,53,0), 'v7.53') 或 'v7.48 – v7.49' -> ((7,48,0), (7,49,0), 'v7.49')。"""
    vs = re.findall(r"v\d+(?:\.\d+)+", ver_str)
    if len(vs) == 1:
        t = _ver_tuple(vs[0])
        return t, t, vs[0]
    if len(vs) == 2:
        lo, hi = _ver_tuple(vs[0]), _ver_tuple(vs[1])
        return lo, hi, vs[1]
    return None


def _extract_about_stages(html: str):
    """从 settlement.html 中解析 ABOUT_STAGES 的阶段与里程碑条目。"""
    m = re.search(r"var ABOUT_STAGES = (\[[\s\S]*?\n\]);", html)
    if not m:
        return None
    block = m.group(1)
    # 按顶层阶段块切分（每个阶段以 `    id: '...'` 开头）
    stage_starts = [sm.start() for sm in re.finditer(r"^\s*\{\s*\n\s*id:\s*'([^']+)'", block, re.M)]
    if not stage_starts:
        return None
    stages = []
    for i, st_pos in enumerate(stage_starts):
        end_pos = stage_starts[i + 1] if i + 1 < len(stage_starts) else len(block)
        chunk = block[st_pos:end_pos]
        def _field(name):
            fm = re.search(rf"\b{name}:\s*'([^']*)'", chunk)
            return fm.group(1) if fm else ""
        items = []
        for im in re.finditer(
            r"\{\s*ver:\s*'([^']*)',\s*date:\s*'([^']*)',\s*tag:\s*'([^']*)',\s*title:\s*'([^']*)',\s*desc:\s*'([^']*)'\s*\}",
            chunk,
        ):
            items.append({
                "ver": im.group(1),
                "date": im.group(2),
                "tag": im.group(3),
                "title": im.group(4),
                "desc": im.group(5),
            })
        stages.append({
            "id": _field("id"),
            "period": _field("period"),
            "range": _field("range"),
            "title": _field("title"),
            "summary": _field("summary"),
            "items": items,
        })
    return stages


def _doc_versions(doc_text: str):
    """文档里 `### v7.N …` 小节标题 → 版本号集合（只取 v7 系）。"""
    return sorted({f"v{x}" for x in re.findall(r"^### v(7(?:\.\d+)+)", doc_text, re.M)},
                  key=_ver_tuple)


def audit(html: str, doc_text: str):
    """跑 A/B 两段判据，返回失败项列表（空 = 通过）。"""
    fails = []
    stages = _extract_about_stages(html)
    if not stages:
        return ["在 settlement.html 里找不到 ABOUT_STAGES 阶段数组"]

    all_items = []
    for st in stages:
        for k in ("period", "range", "title", "summary"):
            if not st[k]:
                fails.append(f"阶段 {st['id'] or '?'} 缺少 {k}")
        if not st["items"]:
            fails.append(f"阶段 {st['id'] or '?'} 没有任何条目")
        all_items.extend(st["items"])

    if not all_items:
        return fails + ["ABOUT_STAGES 中没有任何里程碑条目"]

    spans = []
    for it in all_items:
        sp = _parse_ver_span(it["ver"])
        if not sp:
            fails.append(f"版本号格式不合法：{it['ver']}")
            continue
        lo, hi, hi_str = sp
        if lo > hi:
            fails.append(f"版本区间起止颠倒：{it['ver']}")
        if not re.match(r"^\d{4}-\d{2}-\d{2}$", it["date"]):
            fails.append(f"{it['ver']} 日期格式须为 YYYY-MM-DD：{it['date']}")
        if it["tag"] not in VALID_TAGS:
            fails.append(f"{it['ver']} 类别非法（须为 {sorted(VALID_TAGS)}）：{it['tag']}")
        if not it["title"] or len(it["title"]) > MAX_TITLE_LEN:
            fails.append(f"{it['ver']} 标题为空或超过 {MAX_TITLE_LEN} 字（当前 {len(it['title'])} 字）")
        if len(it["desc"]) > MAX_DESC_LEN:
            fails.append(f"{it['ver']} 说明超过 {MAX_DESC_LEN} 字（当前 {len(it['desc'])} 字），请精炼")
        spans.append((lo, hi, hi_str, it["ver"]))

    # 严格倒序检查：前一条的下界必须大于后一条的上界（允许同次合并区间相邻不重叠）
    for (lo_a, hi_a, _, va), (lo_b, hi_b, _, vb) in zip(spans, spans[1:]):
        if lo_a <= hi_b:
            fails.append(f"版本未严格倒序或区间重叠：{va} 在 {vb} 之前")

    m_ver = re.search(r"var APP_VER = '(v\d+(?:\.\d+)*)';", html)
    if not m_ver:
        fails.append("找不到 var APP_VER")
    elif spans and _ver_tuple(spans[0][2]) != _ver_tuple(m_ver.group(1)):
        fails.append(f"首条最新版本是 {spans[0][2]}，但 APP_VER 是 {m_ver.group(1)}")

    # 文档覆盖：每个 ### v7.N 小节的版本号必须落在某条 [lo, hi] 内
    # 注意：区间如 v7.25–v7.26 覆盖 v7.26.0 / v7.26.1 / v7.26.2（把 hi 末位 0 放宽到同次版本 999）
    def _covered(vt):
        for lo, hi, _, _ in spans:
            hi_eff = (hi[0], hi[1], 999) if hi[2] == 0 else hi
            if lo <= vt <= hi_eff:
                return True
        return False

    missing = [v for v in _doc_versions(doc_text) if not _covered(_ver_tuple(v))]
    if missing:
        fails.append(f"文档有、关于页未覆盖：{missing}")
    return fails


def main():
    with open(HTML, encoding="utf-8") as f:
        html = f.read()
    with open(DOC, encoding="utf-8") as f:
        doc = f.read()

    print("A/B 结构、精炼度与文档覆盖")
    fails = audit(html, doc)
    for msg in fails:
        check(msg, False)
    if not fails:
        stages = _extract_about_stages(html)
        total = sum(len(s["items"]) for s in stages)
        check(f"ABOUT_STAGES 共 {len(stages)} 个阶段 / {total} 项里程碑，严格倒序且首条等于 APP_VER", True)
        check(f"全部条目含 YYYY-MM-DD 日期、合法分类、标题 ≤{MAX_TITLE_LEN} 字、说明 ≤{MAX_DESC_LEN} 字", True)
        check(f"文档里的 v7 小节（{len(_doc_versions(doc))} 个）在关于页全部覆盖", True)

    print("C 反向自证（判据必须能红）")
    # 变异 1：删掉 v7.44 那条
    mut1 = re.sub(r"\s*\{\s*ver:\s*'v7\.44'[^\n]*\n", "\n", html, count=1)
    check("变异 1：删掉 v7.44 条目后，覆盖判据当场转红",
          mut1 != html and any("v7.44" in x for x in audit(mut1, doc)), "变异未生效")
    # 变异 2：把首条版本号改小为 v7.0
    stages = _extract_about_stages(html) or []
    first_ver = stages[0]["items"][0]["ver"] if stages and stages[0]["items"] else ""
    mut2 = html.replace(f"ver: '{first_ver}'", "ver: 'v7.0'", 1)
    check("变异 2：把首条版本号改成 v7.0 后，倒序/APP_VER 判据当场转红",
          bool(first_ver) and mut2 != html and bool(audit(mut2, doc)), "变异未生效")
    # 变异 3：把某条 desc 改成超长工程文（>70字）
    long_desc = "这是一段故意写得很长的工程实现细节" * 6
    mut3 = re.sub(r"(ver:\s*'v7\.44'[^}]*desc:\s*')[^']*(')", rf"\g<1>{long_desc}\g<2>", html, count=1)
    check("变异 3：把 v7.44 说明拉长超 70 字后，精炼度判据当场转红",
          mut3 != html and any("超过" in x for x in audit(mut3, doc)), "变异未生效")
    # 变异 4：文档新增 v7.99
    mut4_doc = doc + "\n### v7.99 只有文档没有关于页\n"
    check("变异 4：文档单方面新增 v7.99 小节后，覆盖判据当场转红",
          any("v7.99" in x for x in audit(html, mut4_doc)), "变异未生效")

    print()
    if ok_all:
        print("收支清算关于页版本演进验收：全部通过 ✅")
        return 0
    print("收支清算关于页版本演进验收：有失败项 ❌")
    return 1


if __name__ == "__main__":
    sys.exit(main())
