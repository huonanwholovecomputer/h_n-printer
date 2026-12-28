#!/usr/bin/env python
# -*- coding: utf-8 -*-
"""
verify_settlement_period.py —— 结算区间（config.periods）验收
（docs/开发计划_结算区间与月结冻结_2026-12-03.md §5.1）

钉住三件事：
  A. 静态接线：periodOf() 是「某一天算哪个结算月」的唯一出口 —— 流水归月、用量取数区间、
     长期耗材摊销的月份桶都走它；区间序列必须首尾相接（保存时硬校验）；新字段不能在建档 /
     云端合并时被静默丢掉；冻结 / 对账 / 批量指定 / 废纸开关的 UI 都接在真实渲染函数上。
  B. 纯函数：区间内日期归到区间标签、区间外回落自然月（未配置区间时与旧口径逐字相同）、
     首尾相接校验（不连续 / 重叠 / 起晚于止 / 日期非法都要拦住）、跨月跨年的日期加减、
     _usageMonthRange 按区间取数。
  C. 变异自证：periodOf 改回 monthKeyOf / 删掉连续性校验 / _usageMonthRange 写死日历月
     ⇒ 必须转红（证明 B 组不是空转）。

用法：python other/tests/verify_settlement_period.py   （退出码 0 = 绿）
"""
import os
import re
import subprocess
import sys
import tempfile
import shutil

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(HERE))
HTML = os.path.join(ROOT, "local_print_tool", "finance", "settlement.html")

fails = []


def check(name, cond, detail=""):
    if cond:
        print("[OK] " + name)
    else:
        fails.append(name)
        print("[FAIL] " + name + ("  -- " + str(detail) if detail else ""))


src = open(HTML, "r", encoding="utf-8").read()
scripts = re.findall(r"<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)</script>", src)
js = "\n;\n".join(scripts)

# ══════════════════════════════════════════════════════════════
# A. 静态接线
# ══════════════════════════════════════════════════════════════
print("── A. 静态接线 ──")

check("版本号已前进到 v7.53 且版本说明补了独立标签页 / 区间 / 月结 / 时间轴比例尺 / 逐单覆盖率 / 删除月份 / 覆盖率筛选 / 分项拆分 / 图表模式 / 冻结误报修复 / 全站翻新 / 入场动画修复 / 评分两位小数 / 多纸库管理 / 评分准则与自动算分 / 月份归月口径修复",
      "var APP_VER = 'v7.53'" in src
      # 只钉「关于页多了这些条目」，不钉中文文案（verify_guard_quality 的棘轮不许新增以文案为契约的判据）
      and "v7.38：" in src
      and "v7.39：" in src
      and "v7.40：" in src
      and "v7.41：" in src
      and "v7.42：" in src
      and "v7.43：" in src
      and "v7.44：" in src
      and "v7.45：" in src
      and "v7.46：" in src
      and "v7.47：" in src
      and "v7.48：" in src
      and "v7.49：" in src
      and "v7.50：" in src
      and "v7.51：" in src
      and "v7.52：" in src
      and "v7.53：" in src,
      "APP_VER 或 about 条目缺失")

check("区间工具齐备：_periodsRaw / periodEntryOf / periodEntries / periodOf / addDaysStr / "
      "periodRangeOf / periodRangeText / periodSeriesProblem",
      all(("function %s(" % n) in js for n in
          ["_periodsRaw", "periodEntryOf", "periodEntries", "periodOf", "addDaysStr",
           "periodRangeOf", "periodRangeText", "periodSeriesProblem"]))

check("periodOf 是唯一出口：先查已配置区间，再回落 monthKeyOf",
      "var list = periodEntries();" in js
      and "if (d >= list[i].start && d <= list[i].end) return list[i].mk;" in js
      and "return monthKeyOf(d);" in js)

mf = js[js.index("function monthFromRecords(key) {"):js.index("function monthRecordCount(")]
check("流水归月全部走 periodOf（expenses / income / scores 三处，切片内不再有 monthKeyOf(r.date)）",
      "if (periodOf(r.date) !== key) return;" in mf
      and "if (periodOf(r.date) === key) income[r.memberId]" in mf
      and "if (periodOf(r.date) === key) (scMap[r.memberId]" in mf
      and "monthKeyOf(r.date)" not in mf)

amk = js[js.index("function allMonthKeys() {"):js.index("function isMonthKey(")]
check("月份下拉的流水归月同样走 periodOf（v7.53：不许再按自然月 monthKeyOf（r.date）收集，"
      "否则跨月区间外的自然月会变成删不掉的空月份）",
      "var mk = periodOf(r.date);" in amk and "monthKeyOf(r.date)" not in amk)

am = js[js.index("function consumableAmort(purchases, usageByMonth, targetKey) {"):
        js.index("function consumableAmortSectionHTML(")]
check("摊销的月份桶跟着区间走：采购归月 / 逐日过滤 / FIFO 当月键 / 累计区间起点",
      "var month = periodOf(e.date);" in am
      and am.count("if (!d || periodOf(d) !== mk) return;") >= 4
      and "var need = dayTotal, mk = periodOf(d);" in am
      and "var months = monthRangeKeys(periodOf(lot.date), targetKey);" in am)

check("用量取数按区间：_usageMonthRange 先查 periodEntryOf，未配置才回落自然月",
      "function _usageMonthRange(key) {" in js
      and "var p = periodEntryOf(key);" in js
      and "if (p) return { start: p.start, end: p.end };" in js)

check("首尾相接硬校验：前一个 end 的次日必须等于后一个 start（重叠 / 断档分文案）",
      "var want = addDaysStr(pe, 1);" in js
      and "if (s !== want) return '区间不连续：" in js
      and "if (s <= pe) return '区间重叠：" in js
      and "if (s > e) return '区间「' + labelOf(it.mk) + '」的起始日不能晚于结束日';" in js)

check("默认日期 / 月份下拉也认区间（新记录不写到区间外，已配置但无流水的月份能选中）",
      "var r = periodRangeOf(key);" in js
      and "if (r) return (t >= r.start && t <= r.end) ? t : r.start;" in js
      and "Object.keys(_periodsRaw()).forEach(function (mk) { if (isMonthKey(mk)) set[mk] = true; });" in js)

check("建档净化 + 云端合并都保留 periods（否则多端一合并区间就静默消失）",
      "if (!c.periods || typeof c.periods !== 'object' || Array.isArray(c.periods)) c.periods = {};" in src
      and "if (!s || !e || s > e) { delete c.periods[mk]; return; }" in src
      and "c.periods[mk] = { start: s, end: e };" in src
      and "periods: (function () {" in src
      and "put(cc.periods); put(lc.periods);" in src)

check("月结冻结：快照读取 / 结清 / 重开 / 漂移检测齐备",
      all(("function %s(" % n) in js for n in
          ["settledRecordOf", "isMonthSettled", "settledSnapshotOf", "monthInputsFingerprint",
           "frozenDriftOf", "_usageDriftKey", "_fmtLocalMinute", "_usageSummaryForSnapshot",
           "settleMonth", "reopenMonth", "_frozenBlock"]))

check("calcMonth / calcMonthWithUsage 在冻结月直接返回快照（先于任何重算）",
      "if (!opts.ignoreSettled) {" in js
      and "var _frzSnap = settledSnapshotOf(m && m.key);" in js
      and "return JSON.parse(JSON.stringify(_frzSnap));" in js
      and "var _frz = settledSnapshotOf(key);" in js)

check("快照必须深拷贝（重算会往返回值挂 amort，直接返回会写脏冻结快照）",
      "JSON.parse(JSON.stringify(_frzSnap))" in js
      and "JSON.parse(JSON.stringify(_frz))" in js)

check("快照留痕：区间 / 输入指纹 / 用量摘要 / 摊销 / 结果",
      "period: { key: key, label: labelOf(key), start: rng.start, end: rng.end }," in js
      and "inputs: monthInputsFingerprint(key)," in js
      and "usage: _usageSummaryForSnapshot(u)," in js
      and "snapshot: snap" in js)

check("冻结后改数据能被认出来（指纹 + 区间 + 用量实际汇总三条都对；不再拿 fetchedAt 当改动）",
      "if (snap.inputs && snap.inputs !== monthInputsFingerprint(key)) {" in js
      and "(snap.period.start !== _p.start || snap.period.end !== _p.end)" in js
      and "out.period = 1;" in js
      and "_usageDriftKey(u) !== _usageDriftKey(snap.usage)" in js
      and "u.fetchedAt !== snap.usage.fetchedAt" not in js)

check("冻结时间按本地时区显示（不直接截断 UTC 字符串）",
      "var when = at ? esc(_fmtLocalMinute(at)) : '';" in js
      and "at.replace('T', ' ').slice(0, 16)" not in js)

check("云端合并保留 records.settled（否则另一台设备一保存，月结就丢了）",
      "settled: (function () {" in src
      and "if (!isMonthKey(mk) || !src[mk] || out[mk]) return;" in src
      and "out[mk] = JSON.parse(JSON.stringify(it));" in src
      and "put(cloudStore && cloudStore.records && cloudStore.records.settled);" in src)

check("区间订单实收仍由 _usageFromOrders 累计（供快照与漂移检测），对账卡片已按需求移除",
      "u.revenueCents = (u.revenueCents || 0) + _orderFinalCents(o);" in js
      and "revenueCents: 0, revenueOrders: 0," in js
      and "function reconCardHTML(" not in js
      and "id=\"reconCard\"" not in js)

check("界面接线：区间徽标 / 冻结条 / 批量指定 / 废纸开关都插在真实渲染里（对账卡已移除）",
      "h += periodBadgeHTML(currentKey);" in js
      and "h += freezeBarHTML(m);" in js
      and "reconCardHTML(" not in js
      and "h += ordBulkBarHTML();" in js
      and "ordSelToggle(this.getAttribute(\\'data-okey\\'),this.checked)" in js
      and "!_ordOnlyUnassigned || !ordRowMember(row)" in js
      and "wasteWearToggleHTML()" in js)

check("废纸磨损补差可关（默认沿用旧口径 = 开；关掉只是不补等效页差）",
      "function wasteWearEnabled() {" in js
      and "if (lastDayW && wasteWearEnabled()) {" in js
      and "if (c.waste_wear_enabled === false || c.waste_wear_enabled === 0 || c.waste_wear_enabled === '0') c.waste_wear_enabled = false;" in src
      and "waste_wear_enabled: (cc.waste_wear_enabled !== undefined)" in src)

check("硒鼓摊销分母改用「实测页数优先」（P3）",
      "ratedPages: kind === 'toner' ? expenseTonerPages(e) : units," in js
      and "function expenseTonerPages(e) {" in js
      and "function expenseActualPages(e) {" in js)

# ══════════════════════════════════════════════════════════════
# B/C. Node VM 侧
# ══════════════════════════════════════════════════════════════

HARNESS = r"""
const fs = require('fs'), vm = require('vm');
const htmlPath = process.argv[2];
const html = fs.readFileSync(htmlPath, 'utf8');
const scripts = [...html.matchAll(/<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)<\/script>/g)].map(m => m[1]);
const js = scripts.join('\n;\n');

const results = [];
const P = (n, c, d) => results.push([n, !!c, d == null ? '' : String(d)]);

function defOf(name) {
  const at = js.indexOf('function ' + name + '(');
  if (at < 0) return '';
  let i = js.indexOf('{', at), depth = 0;
  for (let j = i; j < js.length; j++) {
    if (js[j] === '{') depth++;
    else if (js[j] === '}') { depth--; if (!depth) return js.slice(at, j + 1); }
  }
  return '';
}
function sandbox() {
  const sb = {
    console: { log() {}, warn() {}, error() {} },
    Math, JSON, Object, Array, String, Number, Boolean, Date, RegExp, Error,
    isNaN, isFinite, parseFloat, parseInt, Set, Map,
    STORE: { config: {}, records: {} },
  };
  vm.createContext(sb);
  vm.runInContext('var _periodSig = null, _periodListCache = [];', sb);
  ['ymd', 'labelOf', 'monthKeyOf', 'isMonthKey', 'normDateStr',
   '_periodsRaw', 'periodEntryOf', 'periodEntries', 'periodOf', 'addDaysStr',
   'periodRangeOf', 'periodRangeText', 'periodSeriesProblem', '_usageMonthRange',
   'allMonthKeys'].forEach(n => {
    const d = defOf(n);
    if (!d) { console.log('[FAIL] 取不到 function ' + n + '()（源码改名了？）'); process.exit(3); }
    vm.runInContext(d, sb);
  });
  vm.runInContext("function currentMonthKey() { return '2026-12'; }", sb);
  return sb;
}
const sb = sandbox();
const S = (code) => vm.runInContext(code, sb);
function setPeriods(p) { sb.STORE.config.periods = p; sb.STORE.records = sb.STORE.records || {}; S('_periodSig = null; _periodListCache = [];'); }

/* ── B1 未配置区间：与旧口径逐字相同（零回归）── */
S('STORE.config.periods = {}; STORE.records = { expenses: [], income: [], scores: [], transfers: [], settled: {} };');
P('B1a 无区间：periodOf 就是 monthKeyOf',
  S("periodOf('2026-10-23')") === '2026-10' && S("periodOf('2026-03-01')") === '2026-03',
  S("periodOf('2026-10-23')"));
P('B1b 无区间：_usageMonthRange = 自然月，含闰年 2 月',
  JSON.stringify(S("_usageMonthRange('2026-02')")) === JSON.stringify({ start: '2026-02-01', end: '2026-02-28' })
  && JSON.stringify(S("_usageMonthRange('2024-02')")) === JSON.stringify({ start: '2024-02-01', end: '2024-02-29' }),
  JSON.stringify(S("_usageMonthRange('2026-02')")));
P('B1c 无区间：periodRangeText = 自然月，periodRangeOf.custom = false',
  S("periodRangeText('2026-10')") === '自然月' && S("periodRangeOf('2026-10').custom") === false,
  S("periodRangeText('2026-10')"));

/* ── B2 配了区间：跨月归属 ── */
setPeriods({
  '2026-09': { start: '2026-08-24', end: '2026-09-24' },
  '2026-10': { start: '2026-09-25', end: '2026-10-22' },
  '2026-11': { start: '2026-10-23', end: '2026-11-24' },
});
P('B2a 区间端点首日归本月',
  S("periodOf('2026-08-24')") === '2026-09' && S("periodOf('2026-09-25')") === '2026-10',
  S("periodOf('2026-08-24')") + '/' + S("periodOf('2026-09-25')"));
P('B2b 区间端点末日归本月（次日归下月）',
  S("periodOf('2026-09-24')") === '2026-09' && S("periodOf('2026-09-23')") === '2026-09'
  && S("periodOf('2026-10-22')") === '2026-10' && S("periodOf('2026-10-23')") === '2026-11',
  S("periodOf('2026-09-24')") + '/' + S("periodOf('2026-10-23')"));
P('B2c 区间跨月：10 月的账包含了 9 月下旬的日期',
  S("periodOf('2026-09-30')") === '2026-10' && S("periodOf('2026-10-01')") === '2026-10',
  S("periodOf('2026-09-30')"));
P('B2d 区间外的日期回落自然月（不会掉进空档）',
  S("periodOf('2026-12-31')") === '2026-12' && S("periodOf('2026-01-05')") === '2026-01',
  S("periodOf('2026-12-31')"));
P('B2e 脏日期回落 monthKeyOf（合法月份键仍能归月；纯粹垃圾返回空而不是幽灵月份）',
  S("periodOf('2026-10-05 12:00')") === '2026-10' && S("periodOf('unknown')") === ''
  && S("periodOf('')") === '',
  S("periodOf('unknown')"));

/* ── B3 取数区间 ── */
P('B3a _usageMonthRange 按区间取数（8/24 ~ 9/24）',
  JSON.stringify(S("_usageMonthRange('2026-09')")) === JSON.stringify({ start: '2026-08-24', end: '2026-09-24' }),
  JSON.stringify(S("_usageMonthRange('2026-09')")));
P('B3b 没配区间的月份仍是自然月（同一份档案里混用）',
  JSON.stringify(S("_usageMonthRange('2026-12')")) === JSON.stringify({ start: '2026-12-01', end: '2026-12-31' }),
  JSON.stringify(S("_usageMonthRange('2026-12')")));
P('B3c periodRangeText 显示区间（MM-DD ~ MM-DD）',
  S("periodRangeText('2026-09')") === '08-24 ~ 09-24', S("periodRangeText('2026-09')"));

/* ── B4 序列硬校验 ── */
function prob(list) { return S('periodSeriesProblem(' + JSON.stringify(list) + ')'); }
P('B4a 首尾相接 ⇒ 合法',
  prob([{ mk: '2026-09', start: '2026-08-24', end: '2026-09-24' },
        { mk: '2026-10', start: '2026-09-25', end: '2026-10-22' }]) === '');
P('B4b 中间断一天 ⇒ 报不连续（且指出缺哪天）',
  /不连续/.test(prob([{ mk: '2026-09', start: '2026-08-24', end: '2026-09-24' },
                      { mk: '2026-10', start: '2026-09-26', end: '2026-10-22' }])),
  prob([{ mk: '2026-09', start: '2026-08-24', end: '2026-09-24' },
        { mk: '2026-10', start: '2026-09-26', end: '2026-10-22' }]));
P('B4c 重叠 ⇒ 报重叠',
  /重叠/.test(prob([{ mk: '2026-09', start: '2026-08-24', end: '2026-09-24' },
                    { mk: '2026-10', start: '2026-09-20', end: '2026-10-22' }])));
P('B4d 起始晚于结束 ⇒ 拦住',
  /起始日不能晚于结束日/.test(prob([{ mk: '2026-09', start: '2026-09-30', end: '2026-09-01' }])));
P('B4e 日期非法（2 月 30 日 / 空）⇒ 拦住',
  /不合法/.test(prob([{ mk: '2026-02', start: '2026-02-30', end: '2026-03-03' }]))
  && /不合法/.test(prob([{ mk: '2026-02', start: '', end: '2026-03-03' }])));
P('B4f 乱序输入先排序再判（顺序不影响结论）',
  prob([{ mk: '2026-10', start: '2026-09-25', end: '2026-10-22' },
        { mk: '2026-09', start: '2026-08-24', end: '2026-09-24' }]) === '');

/* ── B5 日期算术（跨月 / 跨年 / 闰年）── */
P('B5a addDaysStr 跨月 / 跨年 / 闰日',
  S("addDaysStr('2026-10-31',1)") === '2026-11-01'
  && S("addDaysStr('2026-12-31',1)") === '2027-01-01'
  && S("addDaysStr('2026-03-01',-1)") === '2026-02-28'
  && S("addDaysStr('2024-03-01',-1)") === '2024-02-29'
  && S("addDaysStr('2026-09-24',1)") === '2026-09-25',
  S("addDaysStr('2026-12-31',1)"));

/* ── B6 下拉月份集合 ── */
S('STORE.records = { expenses: [{ id: "e1", date: "2026-09-03" }], income: [], scores: [], transfers: [{ id: "t1", month: "2026-07" }], settled: { "2026-06": { snapshot: { result: {} } } } };');
setPeriods({ '2026-09': { start: '2026-08-24', end: '2026-09-24' } });
const keys = S('allMonthKeys()');
P('B6a 已配置区间 / 已结清 / 转账月份都出现在月份列表里',
  keys.indexOf('2026-09') >= 0 && keys.indexOf('2026-06') >= 0 && keys.indexOf('2026-07') >= 0,
  keys.join(','));
P('B6b 流水按区间归月（9/3 的账归当月，不因区间起始在 8 月而错位）',
  keys.indexOf('2026-08') < 0, keys.join(','));
P('B6c 当前月总在列表里（可以给新月份做账）', keys.indexOf('2026-12') >= 0, keys.join(','));
/* v7.53：现场 2026-12-28 —— 9 月区间 08-24 ~ 10-06，08-24 的评分被归到 9 月，
   但旧写法按自然月收集月份 ⇒ 下拉里永远留着一个空的「2026年8月」，且删不掉。
   现在只收 periodOf 的结算月，8 月不能再被 08-24 的记录撑出来。 */
S('STORE.records = { expenses: [], income: [], scores: [{ id: "s1", date: "2026-08-24", memberId: "ma", score: 1 }], transfers: [], settled: {} };');
S('STORE.config.periods = { "2026-09": { start: "2026-08-24", end: "2026-09-24" } }; _periodSig = null; _periodListCache = [];');
const keys2 = S('allMonthKeys()');
P('B6d 区间跨月：08-24 的评分只撑 9 月，不产生空「2026年8月」（旧写法必现 8 月）',
  keys2.indexOf('2026-08') < 0 && keys2.indexOf('2026-09') >= 0, keys2.join(','));

/* ── B7 缓存签名：改配置后立即生效 ── */
P('B7a periodEntries 按 start 排序',
  JSON.stringify(S('periodEntries().map(function (x) { return x.mk; })')) === JSON.stringify(['2026-09']),
  JSON.stringify(S('periodEntries().map(function (x) { return x.mk; })')));
setPeriods({ '2026-11': { start: '2026-10-23', end: '2026-11-24' },
             '2026-09': { start: '2026-08-24', end: '2026-09-24' } });
P('B7b 改了 config.periods 之后 periodOf 立刻换口径（缓存按签名失效）',
  S("periodOf('2026-11-01')") === '2026-11' && S("periodOf('2026-09-01')") === '2026-09',
  S("periodOf('2026-11-01')"));

/* ── 汇总 ── */
let bad = 0;
for (const [n, ok, d] of results) {
  if (ok) console.log('[OK] ' + n);
  else { bad++; console.log('[FAIL] ' + n + (d ? '  -- ' + d : '')); }
}
console.log('\n' + (results.length - bad) + '/' + results.length + ' passed');
process.exit(bad ? 1 : 0);
"""

print("\n── B. 纯函数（Node VM）──")


def run_harness(path, tag):
    d = tempfile.mkdtemp(prefix="settle_period_")
    hf = os.path.join(d, tag + ".js")
    with open(hf, "w", encoding="utf-8") as f:
        f.write(HARNESS)
    r = subprocess.run(["node", hf, path], capture_output=True, text=True, encoding="utf-8", errors="replace")
    out = (r.stdout or "") + (r.stderr or "")
    shutil.rmtree(d, ignore_errors=True)
    return r.returncode, out


code, out = run_harness(HTML, "harness")
for line in out.splitlines():
    if line.startswith("[OK]") or line.startswith("[FAIL]") or line.endswith("passed"):
        print("  " + line)
if code == 3:
    print("[FATAL] harness 无法构建（源码结构变了）")
    sys.exit(1)
b_ok = code == 0
check("B 组纯函数全部通过（区间归月 / 首尾相接 / 取数区间 / 日期算术 / 月份集合）", b_ok,
      "；".join(l for l in out.splitlines() if l.startswith("[FAIL]"))[:400])

# ══════════════════════════════════════════════════════════════
# C. 变异自证
# ══════════════════════════════════════════════════════════════
print("\n── C. 变异自证（改坏 ⇒ 必须变红）──")

MUTANTS = [
    ("periodOf 改回 monthKeyOf（区间形同虚设）",
     "  var list = periodEntries();\n  for (var i = 0; i < list.length; i++) {",
     "  var list = [];\n  for (var i = 0; i < list.length; i++) {"),
    ("删掉首尾相接校验（断档没人拦）",
     "      if (s !== want) return '区间不连续：",
     "      if (false) return '区间不连续："),
    ("_usageMonthRange 写死日历月（用量按自然月拉）",
     "  var p = periodEntryOf(key);\n  if (p) return { start: p.start, end: p.end };",
     "  var p = null;\n  if (p) return { start: p.start, end: p.end };"),
    ("allMonthKeys 退回自然月归集（8/24 的评分撑出空八月 ⇒ 删不掉）",
     "      var mk = periodOf(r.date);\n      if (isMonthKey(mk)) set[mk] = true;",
     "      var mk = monthKeyOf(r.date);\n      if (isMonthKey(mk)) set[mk] = true;"),
]

for name, old, new in MUTANTS:
    if old not in src:
        check("变异「%s」：锚点存在（锚点没了 ⇒ 变异自证空转）" % name, False, old[:70])
        continue
    d = tempfile.mkdtemp(prefix="settle_period_m_")
    mp = os.path.join(d, "mutant.html")
    with open(mp, "w", encoding="utf-8") as f:
        f.write(src.replace(old, new, 1))
    mcode, mout = run_harness(mp, "harness_m")
    shutil.rmtree(d, ignore_errors=True)
    reds = [ln for ln in mout.splitlines() if ln.startswith("[FAIL]")]
    check("变异「%s」后必须转红（%d 条 FAIL、exit=%s）" % (name, len(reds), mcode),
          mcode != 0 and len(reds) >= 1,
          "；".join(x[:90] for x in reds[:2]) or mout[-200:])

print("")
if fails:
    print("FAILED: %d 项" % len(fails))
    for f in fails:
        print("  - " + f)
    sys.exit(1)
print("ALL PASS —— 结算区间验收通过")
sys.exit(0)
