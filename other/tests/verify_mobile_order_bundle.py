# -*- coding: utf-8 -*-
"""验收：移动端（小程序 / Android）的文件排序与集合卡片（2026-12-01，Phase 6）

计划 §Phase 6 要求「小程序与 Android 的文件列表支持排序 + 捆绑集合 + 提交带
sort_index/bundle_id/bundle_label」，本脚本钉四件事：

  A. 小程序：卡片根节点、排序行、集合头、提交 payload 三字段都在；
     折叠只用 `bundle-hidden`（display:none），不删元素（data-index 必须是真实下标）；
     预览/删除用 catchtap（否则点它们会冒泡到卡片根节点、在多选模式下误勾选）。
  B. 小程序逻辑（真跑 index.js 里的函数，不是静态看字符串）：
     集合标记重算、整块移动（上移/下移/置顶）、折叠隐藏、单成员自动解散、
     非连续勾选后成员仍连续、多选模式下排序按钮失效。
  C. Android：print.js / styles.css 有同一套能力与三字段，且深色主题有覆盖。
  D. 变异自证：把「整块移动」退化成「单文件移动」，B 段必须红。

退出码 0 = 全绿。跑法：
    python other/tests/verify_mobile_order_bundle.py
"""
import io
import json
import os
import re
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
MINI = os.path.join(ROOT, "mobile_apps", "h_n_print", "pages", "index")
ANDROID = os.path.join(ROOT, "mobile_apps", "android_app", "www")
NODE = "node"

_results = []


def check(name, cond, detail=""):
    ok = bool(cond)
    _results.append((name, ok, detail))
    print(("  PASS  " if ok else "  FAIL  ") + name + (("  —— " + str(detail)) if (detail and not ok) else ""))
    return ok


def read(path):
    with io.open(path, encoding="utf-8") as f:
        return f.read()


def run_node(script, *args):
    """跑一段 node 脚本，返回 (exit_code, stdout, stderr)。"""
    tmpdir = tempfile.mkdtemp(prefix="hn_mobile_")
    path = os.path.join(tmpdir, "probe.js")
    with io.open(path, "w", encoding="utf-8") as f:
        f.write(script)
    try:
        p = subprocess.run([NODE, path] + list(args), capture_output=True, timeout=120)
        return p.returncode, p.stdout.decode("utf-8", "replace"), p.stderr.decode("utf-8", "replace")
    finally:
        try:
            os.remove(path)
            os.rmdir(tmpdir)
        except OSError:
            pass


# ─────────────────────────── A. 小程序静态 ───────────────────────────
def check_mini_static():
    js = read(os.path.join(MINI, "index.js"))
    wxml = read(os.path.join(MINI, "index.wxml"))
    wxss = read(os.path.join(MINI, "index.wxss"))

    check("A1 卡片根节点带 wx:key=\"_uid\"（稳定身份，排序后异步回调不串位）",
          'wx:key="_uid"' in wxml)
    check("A2 提交 payload 带 sort_index / bundle_id / bundle_label",
          all(k in js for k in ("sort_index:", "bundle_id:", "bundle_label:")),
          [k for k in ("sort_index:", "bundle_id:", "bundle_label:") if k not in js])
    check("A3 payload 里 sort_index 用 map 下标（不是事后另算的序号）",
          re.search(r"printableFiles\.map\(\s*\(?\s*f\s*,\s*\w+\s*\)?\s*=>", js) is not None
          or re.search(r"\.map\(\s*\(\s*f\s*,\s*\w+\s*\)\s*=>", js) is not None)

    check("A4 折叠用 bundle-hidden 类（不是 wx:if 删元素）",
          "bundle-hidden" in wxml and "bundle-hidden" in wxss)
    check("A5 bundle-hidden 只做 display:none",
          re.search(r"\.bundle-hidden\s*\{[^}]*display\s*:\s*none", wxss) is not None)
    check("A6 卡片根节点没有 wx:if 级别的删元素（集合成员折叠后仍可被点到）",
          "wx:if" not in wxml.split('class="file-card')[1][:400] if 'class="file-card' in wxml else True)

    check("A7 预览/删除按钮用 catchtap（否则冒泡到卡片根节点会误勾选）",
          'catchtap="onPreviewFile"' in wxml and 'catchtap="onRemoveFile"' in wxml)
    check("A8 排序行用 catchtap + order-btn-disabled 灰化",
          'catchtap="onFileMoveUp"' in wxml and 'catchtap="onFileMoveDown"' in wxml
          and 'catchtap="onFileMoveTop"' in wxml and "order-btn-disabled" in wxml)
    check("A9 集合头有折叠/解绑入口且用 catchtap",
          'catchtap="onToggleBundleCollapse"' in wxml and 'catchtap="onUnbundle"' in wxml)
    check("A10 卡片根节点绑定 onToggleBundlePick 且该方法非多选模式直接返回",
          'bindtap="onToggleBundlePick"' in wxml
          and re.search(r"onToggleBundlePick\(e\)\s*\{\s*\n\s*if\s*\(!this\.data\.bundleMode\)\s*return", js) is not None)

    check("A11 卡片高度算式认集合头与排序行（否则折叠/展开后列表高度会错）",
          "BUNDLE_HEAD_RPX" in js and "ORDER_ROW_RPX" in js)
    check("A12 高度累加跳过折叠成员（bundleHidden）",
          len(re.findall(r"bundleHidden", js)) >= 3)
    check("A13 集合只剩 1 个成员自动解散（清 bundleId / bundleLabel）",
          re.search(r"dissolve\s*=\s*!!bid\s*&&\s*count\s*<\s*2", js) is not None)

    check("A14 上传中的文件不许调顺序（防上传回调用错下标）",
          "上传中的文件先别调顺序" in js)
    check("A15 集合成员在数据里必须连续（重算时按首次出现位置重排兜底）",
          "首次出现位置" in js or "emitted" in js)

    # 2026-12-05 现场：多选底栏 fixed bottom:0 被悬浮 tabBar 盖住，「捆成集合/取消」只露半截。
    # tabBar = bottom 12rpx + 高 110rpx ⇒ 底栏底边必须 ≥122rpx（这里按 132rpx + 安全区钉住）。
    bar = re.search(r"\.bundle-bar\s*\{([^}]*)\}", wxss)
    bar_css = bar.group(1) if bar else ""
    m_bottom = re.search(r"bottom\s*:\s*calc\(\s*(\d+)rpx\s*\+\s*env\(safe-area-inset-bottom\)", bar_css)
    check("A16 多选底栏浮在悬浮 tabBar 上方（bottom ≥ 122rpx + 安全区）",
          bool(bar) and bool(m_bottom) and int(m_bottom.group(1)) >= 122,
          ("bottom=" + (m_bottom.group(1) if m_bottom else "?")) if bar else "缺少 .bundle-bar")
    m_side = re.search(r"left\s*:\s*80rpx", bar_css) and re.search(r"right\s*:\s*80rpx", bar_css)
    check("A17 多选底栏与 tabBar 同款左右内缩（80rpx，不再整条通到屏幕边）", bool(m_side))


# ─────────────────────── B. 小程序逻辑（真跑函数） ───────────────────────
HARNESS = r"""
const fs = require('fs')
const SRC = process.argv[2]

const noop = function () {}
const chain = { in: () => chain, select: () => chain, boundingClientRect: () => chain, exec: () => chain }
const wxStub = new Proxy({}, {
  get(t, k) {
    if (k === 'getStorageSync') return () => ''
    if (k === 'getSystemInfoSync') return () => ({ windowWidth: 375, windowHeight: 700, pixelRatio: 2, statusBarHeight: 20, safeArea: { bottom: 700 }, screenHeight: 700 })
    if (k === 'getWindowInfo') return () => ({ windowWidth: 375, windowHeight: 700, pixelRatio: 2, statusBarHeight: 20, safeArea: { bottom: 700 }, screenHeight: 700 })
    if (k === 'getDeviceInfo') return () => ({ platform: 'devtools', brand: 'x', model: 'x', system: 'x' })
    if (k === 'getAppBaseInfo') return () => ({ SDKVersion: '3.0.0', language: 'zh_CN', version: '8.0.0' })
    if (k === 'createSelectorQuery') return () => chain
    if (k === 'getMenuButtonBoundingClientRect') return () => ({ top: 0, height: 0, bottom: 0 })
    if (k === 'nextTick') return (fn) => { if (fn) fn() }
    return () => undefined
  }
})
const requireStub = (p) => {
  if (p.indexOf('config') >= 0) return { CONFIG: { BASE_URL: '' } }
  if (p.indexOf('request') >= 0) return { request: () => ({}), createPollScheduler: () => ({ schedule: noop, cancel: noop }) }
  if (p.indexOf('pages') >= 0) return { countPagesInRange: () => ({ pages: 1, start: 1, end: 1 }), pageRangeSet: () => ({}), chargeUnits: () => 1, rangePages: () => 1 }
  return {}
}
// 这个页面是 Component({}) 不是 Page({})：方法在 def.methods 里，data 是对象字面量
let captured = null
const Component = (def) => { captured = def }
const Page = (def) => { if (!captured) captured = def }
const getApp = () => ({ globalData: {}, on: noop, off: noop })

const src = fs.readFileSync(SRC, 'utf8')
// 末尾追加 return：把模块作用域里的纯函数与常量带出来（卡片高度算式是模块级函数，不在 methods 里）
const mod = new Function('require', 'Page', 'Component', 'getApp', 'wx', 'console',
  src + '\n;return { _fileCardHeightRpx: (typeof _fileCardHeightRpx === "function") ? _fileCardHeightRpx : null,' +
        ' ORDER_ROW_RPX: (typeof ORDER_ROW_RPX !== "undefined") ? ORDER_ROW_RPX : null };')(
  requireStub, Page, Component, getApp, wxStub, console)
if (!captured) { console.log(JSON.stringify({ fatal: 'Component() 没被调用' })); process.exit(3) }

const baseMethods = captured.methods ? Object.assign({}, captured.methods) : Object.assign({}, captured)
const baseData = (typeof captured.data === 'function') ? captured.data() : (captured.data || {})

function makePage(data) {
  const page = Object.assign({}, baseMethods)
  page.data = Object.assign({}, baseData, data || {})
  page.setData = function (patch) {
    Object.keys(patch).forEach((k) => { this.data[k] = patch[k] })
  }
  return page
}
function f(id, extra) { return Object.assign({ _uid: id, name: 'f' + id + '.pdf', sizeDisplay: '1 KB', pageCount: 1, bundleId: '', bundleLabel: '', entering: false, removing: false }, extra || {}) }
function ids(list) { return list.map((x) => x._uid) }
const ev = (index) => ({ currentTarget: { dataset: { index: index } } })

const out = {}
try {

// B1 集合标记：连续两个成员 → 首成员 bundleFirst、count=2、非首成员 hidden=false
{
  const p = makePage({ selectedFiles: [], bundleMode: false, bundleCollapsed: {} })
  const r = p._recomputeBundles([f(1, { bundleId: 'b1', bundleLabel: '集合 1' }), f(2, { bundleId: 'b1', bundleLabel: '集合 1' }), f(3)])
  out.B1 = ids(r).join(',') === '1,2,3' && r[0].bundleFirst === true && r[0].bundleCount === 2 &&
    r[1].bundleFirst === false && r[1].bundleHidden === false && r[2].bundleCount === 0 && r[2].bundleFirst === false
}

// B2 折叠后非首成员 bundleHidden=true（首成员仍在）
{
  const p = makePage({ selectedFiles: [], bundleMode: false, bundleCollapsed: { b1: true } })
  const r = p._recomputeBundles([f(1, { bundleId: 'b1' }), f(2, { bundleId: 'b1' }), f(3)])
  out.B2 = r[0].bundleHidden === false && r[1].bundleHidden === true && r[2].bundleHidden === false
}

// B3 单成员集合自动解散
{
  const p = makePage({ selectedFiles: [], bundleMode: false, bundleCollapsed: {} })
  const r = p._recomputeBundles([f(1, { bundleId: 'b1', bundleLabel: '集合 9' }), f(2)])
  out.B3 = r[0].bundleId === '' && r[0].bundleLabel === '' && r[0].bundleCount === 0 && r[0].bundleFirst === false
}

// B4 整块下移：集合 b1(1,2) 与 3 交换 → 3,1,2
{
  const p = makePage({ selectedFiles: [f(1, { bundleId: 'b1' }), f(2, { bundleId: 'b1' }), f(3)], bundleMode: false, bundleCollapsed: {} })
  p.data.selectedFiles = p._recomputeBundles(p.data.selectedFiles)
  p._moveFileBlock(ev(0), 1)
  out.B4 = ids(p.data.selectedFiles).join(',') === '3,1,2'
}

// B5 整块上移：4,1,2 → 1,2,4
{
  const p = makePage({ selectedFiles: [f(4), f(1, { bundleId: 'b1' }), f(2, { bundleId: 'b1' })], bundleMode: false, bundleCollapsed: {} })
  p.data.selectedFiles = p._recomputeBundles(p.data.selectedFiles)
  p._moveFileBlock(ev(2), -1)
  out.B5 = ids(p.data.selectedFiles).join(',') === '1,2,4'
}

// B6 置顶：3,4,1,2 → 1,2,3,4
{
  const p = makePage({ selectedFiles: [f(3), f(4), f(1, { bundleId: 'b1' }), f(2, { bundleId: 'b1' })], bundleMode: false, bundleCollapsed: {} })
  p.data.selectedFiles = p._recomputeBundles(p.data.selectedFiles)
  p._moveFileBlock(ev(2), 0)
  out.B6 = ids(p.data.selectedFiles).join(',') === '1,2,3,4'
}

// B7 多选模式下排序失效（按按钮不该动）
{
  const p = makePage({ selectedFiles: [f(1), f(2), f(3)], bundleMode: true, bundleCollapsed: {} })
  p.data.selectedFiles = p._recomputeBundles(p.data.selectedFiles)
  p._moveFileBlock(ev(0), 1)
  out.B7 = ids(p.data.selectedFiles).join(',') === '1,2,3'
}

// B8 上传中的文件不许动
{
  const p = makePage({ selectedFiles: [f(1, { uploading: true }), f(2), f(3)], bundleMode: false, bundleCollapsed: {} })
  p.data.selectedFiles = p._recomputeBundles(p.data.selectedFiles)
  p._moveFileBlock(ev(0), 1)
  out.B8 = ids(p.data.selectedFiles).join(',') === '1,2,3'
}

// B9 非连续勾选捆成集合：勾 1 与 3（列表 1,2,3）→ 成员连续、插入点在最小下标处
{
  const p = makePage({ selectedFiles: [f(1), f(2), f(3)], bundleMode: true, bundleCollapsed: {}, bundlePicked: {} })
  p.data.selectedFiles = p._recomputeBundles(p.data.selectedFiles)
  p.setData({ bundlePicked: { 1: true, 3: true }, bundlePickCount: 2 })
  p.onConfirmBundle()
  const list = p.data.selectedFiles
  out.B9 = ids(list).join(',') === '1,3,2' && list[0].bundleId !== '' && list[0].bundleId === list[1].bundleId &&
    list[2].bundleId === '' && list[0].bundleCount === 2 && p.data.bundleMode === false
}

// B10 卡片高度：带 orderRow 的卡片比不带的高 ORDER_ROW_RPX
{
  const base = f(1)
  const withRow = f(1, { orderRow: true })
  const h1 = mod._fileCardHeightRpx(base)
  const h2 = mod._fileCardHeightRpx(withRow)
  out.B10 = !!mod.ORDER_ROW_RPX && Math.abs((h2 - h1) - mod.ORDER_ROW_RPX) < 0.01
  out.B10_detail = [h1, h2, mod.ORDER_ROW_RPX]
}

// B11 折叠后列表目标高度变小（_recalcFileListHeight 跳过 bundleHidden；高度是补间驱动，读 _fileListPx）
{
  const p1 = makePage({ selectedFiles: [f(1, { bundleId: 'b1' }), f(2, { bundleId: 'b1' }), f(3)], bundleMode: false, bundleCollapsed: {} })
  p1.data.selectedFiles = p1._recomputeBundles(p1.data.selectedFiles)
  p1._recalcFileListHeight()
  const hOpen = p1._fileListPx
  const p2 = makePage({ selectedFiles: [f(1, { bundleId: 'b1' }), f(2, { bundleId: 'b1' }), f(3)], bundleMode: false, bundleCollapsed: { b1: true } })
  p2.data.selectedFiles = p2._recomputeBundles(p2.data.selectedFiles)
  p2._recalcFileListHeight()
  const hClosed = p2._fileListPx
  out.B11 = typeof hOpen === 'number' && typeof hClosed === 'number' && hOpen > 0 && hClosed < hOpen
  out.B11_detail = [hOpen, hClosed]
}
} catch (e) { out.B_crash = String((e && e.stack) || e) }

console.log(JSON.stringify(out))
process.exit(0)
"""


def check_mini_logic():
    code, out, err = run_node(HARNESS, os.path.join(MINI, "index.js"))
    if code != 0:
        check("B0 node 跑得起来（Page 定义可捕获）", False, (err or out)[-600:])
        return
    try:
        data = json.loads(out.strip().splitlines()[-1])
    except Exception as e:  # noqa: BLE001
        check("B0 探针输出可解析", False, "%s / %s" % (e, out[-400:]))
        return
    names = {
        "Bcrash": "逻辑探针全程无异常",
        "B1": "集合标记重算：首成员 bundleFirst、count=2、其余成员不隐藏",
        "B2": "折叠后只有非首成员 bundleHidden",
        "B3": "单成员集合自动解散（清 bundleId/bundleLabel）",
        "B4": "整块下移（集合作为一个单元越过下一个文件）",
        "B5": "整块上移（集合作为一个单元越过上一个文件）",
        "B6": "整块置顶",
        "B7": "多选模式下排序按钮失效",
        "B8": "上传中的文件不许调顺序",
        "B9": "非连续勾选捆成集合后成员连续、插入点在最小下标",
        "B10": "卡片高度算式认 orderRow（+72rpx）",
        "B11": "折叠后列表高度变小（跳过 bundleHidden）",
    }
    for k, label in names.items():
        if k == "Bcrash":
            crash = data.get("B_crash")
            check("B0 " + label, not crash, crash)
            continue
        detail = data.get(k + "_detail") if not data.get(k) else ""
        check(k + " " + label, data.get(k) is True, detail)


# ─────────────────────────── C. Android ───────────────────────────
def check_android():
    js = read(os.path.join(ANDROID, "print.js"))
    css = read(os.path.join(ANDROID, "styles.css"))

    check("C1 提交 payload 带 sort_index / bundle_id / bundle_label",
          all(k in js for k in ("sort_index:", "bundle_id:", "bundle_label:")),
          [k for k in ("sort_index:", "bundle_id:", "bundle_label:") if k not in js])
    check("C2 有同一套集合/排序函数",
          all(n in js for n in ("_recomputeBundles", "_moveBounds", "moveFileBlock", "bundleHeaderHTML")))
    check("C3 折叠类与深色主题覆盖都在 styles.css",
          ".bundle-hidden" in css and ".theme-dark .bundle-head" in css)
    check("C4 上传中的文件不许调顺序",
          "上传中的文件先别调顺序" in js or "上传中" in js)
    check("C5 集合只剩 1 个自动解散",
          "dissolve" in js or "count < 2" in js)
    check("C6 卡片仍带稳定身份 _uid（异步回调用它定位）",
          js.count("_uid") >= 5, js.count("_uid"))


# ─────────────────────────── D. 变异自证 ───────────────────────────
def check_mutation():
    """把「整块移动」退化成「单文件移动」，B4 必须变红。"""
    src = read(os.path.join(MINI, "index.js"))
    broken = src.replace(
        "const block = this._fileBlockRange(files, index)",
        "const block = { start: index, end: index }", 1)
    if broken == src:
        check("D0 变异点存在（_moveFileBlock 里取整块区间）", False, "没找到要改的那一行")
        return
    tmpdir = tempfile.mkdtemp(prefix="hn_mobile_mut_")
    path = os.path.join(tmpdir, "index_mut.js")
    with io.open(path, "w", encoding="utf-8") as f:
        f.write(broken)
    try:
        code, out, err = run_node(HARNESS, path)
        data = {}
        if code == 0:
            try:
                data = json.loads(out.strip().splitlines()[-1])
            except Exception:  # noqa: BLE001
                data = {}
        check("D1 变异后 B4（整块下移）必须变红", data.get("B4") is False,
              "B4=%r stderr=%s" % (data.get("B4"), (err or "")[-300:]))
        check("D2 变异后 B1（标记重算）不受影响", data.get("B1") is True)
    finally:
        try:
            os.remove(path)
            os.rmdir(tmpdir)
        except OSError:
            pass


def main():
    if not os.path.isdir(MINI):
        print("找不到小程序目录：%s" % MINI)
        return 2
    print("A. 小程序静态接线")
    check_mini_static()
    print("B. 小程序逻辑（真跑 index.js）")
    check_mini_logic()
    print("C. Android 同源")
    check_android()
    print("D. 变异自证")
    check_mutation()

    failed = [r for r in _results if not r[1]]
    print("")
    print("结果：%d 条检查，%d 失败" % (len(_results), len(failed)))
    if failed:
        for name, _ok, detail in failed:
            print("  红：%s %s" % (name, detail))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
