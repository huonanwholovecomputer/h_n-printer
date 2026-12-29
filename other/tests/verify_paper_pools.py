# -*- coding: utf-8 -*-
"""验收 · v7.51「多纸库管理、可切换归属优先级与订单批量转移」

判据：
  A. 静态接线 —— paperPools / orderPaperPoolMap / paperPoolPriority 的迁移/净化/合并、
     侧边栏「纸库管理」tab、采购页纸库下拉、摊销与分摊按纸库渲染、批量转移入口。
  B. Node VM 逻辑实测：
     B1  零纸库配置（paperPools=[]）与旧全队口径 100% 一致（零回归）；
     B2  历史保护（effective_from）：切换日前的订单自动落兜底库，历史月份账目一分不变；
     B3  归属优先级切换（member vs device）：跨主机推单按配置分别归属成员库或设备库，
         且人工转移（orderPaperPoolMap）永远最高优先（不受 effective_from 与优先级限制）；
     B4  双纸库独立 FIFO 摊销：各自只消费本纸库 sheetsByDayPool，绝不跨库借量；
         单纸库库存用尽记入 uncoveredPool；同纸库多人轮流采购按 FIFO 分别返还各自采购人；
     B5  calcMonth 四场景财务算例与三条全局恒等式（Σnet≡0、ΣbookPL≡ΣactualPL≡Π）：
         ① 自买自用（0 跨人转账、个人/团队账面如实扣成本）；
         ② 公用库按张分摊（不用该库的人 0 元）；
         ③ 跨库借纸转移（自动生成补款建议转账）；
         ④ 过渡切换月（前后两段准确分摊）；
     B6  轻量废纸：自动预估按失败单所属纸库精准扣减，手填废纸扣入该成员当月主用/默认纸库。
  C. 变异自证（5 条变异，每条必须让对应判据转红，证明断言不是空转）。

用法：python other/tests/verify_paper_pools.py
"""
import io
import os
import re
import subprocess
import sys

sys.stdout = io.TextIOWrapper(sys.stdout.buffer, encoding="utf-8", errors="replace", line_buffering=True)
REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
HTML = os.path.join(REPO, "local_print_tool", "finance", "settlement.html")
src = open(HTML, encoding="utf-8").read()

ok_all = True


def check(name, cond, detail=""):
    global ok_all
    if cond:
        print(f"  [PASS] {name}")
    else:
        ok_all = False
        print(f"  [FAIL] {name}" + (f"  -- {detail}" if detail else ""))


print("\n=== A. 静态接线 ===")
check("A1 侧边栏与主区域新增 paper 纸库管理 tab",
      'data-tab="paper"' in src and 'id="tab-paper"' in src and "function renderPaperPools()" in src)
check("A2 migrateConfig / sanitizeStore / mergeStores 覆盖 paperPools / orderPaperPoolMap / paperPoolPriority",
      src.count("orderPaperPoolMap") >= 10
      and src.count("paperPools") >= 10
      and src.count("paperPoolPriority") >= 6)
check("A3 归属解析函数支持 member/device 可切换优先级与人工最高优先",
      "function paperPoolResolutionForOrder(o)" in src
      and "function getPaperPoolPriority()" in src
      and "function setPaperPoolPriority(val)" in src)
check("A4 采购页与摊销表保留旧口径（未建纸库时零回归）且支持纸库下拉",
      "function updExpPaperPool(id, val)" in src
      and "var _amOwnerTh = _amHasPools ?" in src
      and "unit === 'sheetsInPool'" in src)
check("A5 纸库页与云端订单明细均提供多选批量转移与恢复默认",
      "function batchSetOrderPaperPool(" in src
      and "function ppToggleOrderSelect(" in src
      and "function toggleCloudPaperBatchMode()" in src
      and 'onclick="batchSetOrderPaperPool(_ppBatchTargetId' in src)
check("A6 密码锁复用 expense，不向 PASSWORD_KEYS 注入新模块",
      "var PASSWORD_KEYS = ['score', 'expense', 'income', 'transfer', 'settings', 'auth', 'orderstatus', 'orderprinter'];" in src)

m_script = re.findall(r"<script>([\s\S]*?)</script>", src)
main_js = max(m_script, key=len)

VM_HARNESS = r"""
const vm = require('vm');
const fs = require('fs');
const htmlPath = process.argv[1];
const mut = process.argv[2] || '';
let html = fs.readFileSync(htmlPath, 'utf8');
const scripts = [...html.matchAll(/<script>([\s\S]*?)<\/script>/g)].map(m => m[1]);
let code = scripts.reduce((a, b) => a.length > b.length ? a : b, '');

if (mut === 'break_effective_from') {
  code = code.replace('return day >= p.effective_from;', 'return true;');
} else if (mut === 'break_manual_priority') {
  code = code.replace("if (oid && omap[oid]) {", "if (false && oid && omap[oid]) {");
} else if (mut === 'break_device_priority') {
  code = code.replace("var first = (pri === 'device') ? tryDevice() : tryMember();",
                      "var first = tryMember();");
} else if (mut === 'break_pool_bucket') {
  code = code.replace("var bKey = lot.printerId || lot.paperPoolId || '';",
                      "var bKey = lot.printerId || '';");
} else if (mut === 'break_pool_weight') {
  code = code.replace("if (kind === 'paper' && ppid) {", "if (false && kind === 'paper' && ppid) {");
} else if (mut === 'break_zero_lot_uncovered') {
  code = code.replace("if (hasPaperPools()) {\n    getPaperPools().forEach", "if (false && hasPaperPools()) {\n    getPaperPools().forEach");
}

const dummyEl = () => ({
  innerHTML: '', textContent: '', value: '', style: {},
  classList: { add(){}, remove(){}, toggle(){}, contains(){ return false; } },
  addEventListener(){}, removeEventListener(){}, setAttribute(){}, getAttribute(){ return ''; },
  querySelector(){ return null; }, querySelectorAll(){ return []; },
  closest(){ return null; }, appendChild(){}, removeChild(){}, focus(){}
});
const ctx = {
  console, Math, Date, JSON, Object, Array, String, Number, Boolean, RegExp, Error, parseInt, parseFloat, isNaN, isFinite,
  encodeURIComponent, decodeURIComponent, setTimeout: () => 0, clearTimeout: () => {},
  setInterval: () => 0, clearInterval: () => {},
  localStorage: { getItem(){ return null; }, setItem(){}, removeItem(){} },
  sessionStorage: { getItem(){ return null; }, setItem(){}, removeItem(){} },
  location: { search: '', hash: '', pathname: '/' },
  document: {
    documentElement: dummyEl(), body: dummyEl(),
    getElementById: () => null, querySelector: () => null, querySelectorAll: () => [],
    addEventListener: () => {}, createElement: () => dummyEl(), activeElement: null
  },
  addEventListener: () => {},
  removeEventListener: () => {},
  matchMedia: () => ({ matches: false, addEventListener(){} }),
  navigator: { clipboard: { writeText: () => Promise.resolve() } },
  fetch: () => Promise.resolve({ json: () => Promise.resolve({}) }),
};
ctx.window = ctx;
ctx.globalThis = ctx;
vm.createContext(ctx);
// Skip the trailing DOM boot IIFE cleanly
const bootIdx = code.lastIndexOf('\n(function () {');
if (bootIdx > 0) code = code.slice(0, bootIdx);
vm.runInContext(code, ctx);

const results = [];
const P = (name, cond, detail = '') => results.push({ name, ok: !!cond, detail: String(detail || '') });

const mkOrder = (id, day, ownerName, clientId, sheets, status = 'sent') => ({
  order_id: id, order_number: 'HN' + day.replace(/-/g, '') + '-' + String(id).padStart(4, '0'),
  openid: 'local', owner_name: ownerName, source: 'local', status,
  created_at: day + ' 10:00:00', received_client: clientId, received_label: ownerName + '的设备',
  files: [{ file_name: 'f.pdf', status: status === 'sent' ? 'sent' : status, copies: 1,
            page_count: sheets, effective_pages: sheets, total_pages: sheets,
            sheets: sheets, total_sheets: sheets, duplex: 'off' }]
});

// Setup 3 members: A (mA), B (mB), C (mC)
function baseStore(pools, map, pri) {
  const s = ctx.migrateConfig({
    config: {
      members: [
        { id: 'mA', name: '成员A', color: '#4472C4' },
        { id: 'mB', name: '成员B', color: '#548235' },
        { id: 'mC', name: '成员C', color: '#ED7D31' },
      ],
      purchaseBasis: 'usage',
      paperPools: pools || [],
      orderPaperPoolMap: map || {},
      paperPoolPriority: pri || 'member',
      waste_paper: {},
    },
    records: { expenses: [], income: [], scores: [], transfers: [], settled: {} },
    notes: {}
  });
  ctx.STORE = s;
  ctx._authDevices = [
    { client_id: 'DEV-A', owner_name: '成员A' },
    { client_id: 'DEV-B', owner_name: '成员B' },
    { client_id: 'DEV-C', owner_name: '成员C' },
  ];
  return s;
}

// ---------- B1: Zero paper pools = 100% legacy ----------
baseStore([], {}, 'member');
ctx.STORE.records.expenses = [
  { id: 'e1', date: '2026-10-01', item: 'A4纸', kind: 'paper', units: 1000, amount: 100, payer: 'mC' }
];
const uLeg = ctx._usageFromOrders([
  mkOrder(1, '2026-10-05', '成员A', 'DEV-A', 200),
  mkOrder(2, '2026-10-06', '成员B', 'DEV-B', 300),
]);
const amLeg = ctx.consumableAmort(ctx.STORE.records.expenses, { '2026-10': uLeg }, '2026-10');
const rLeg = ctx.calcMonth(ctx.monthFromRecords('2026-10'), { usage: uLeg, amort: amLeg });
P('B1 零纸库走全队旧口径（500张摊¥50，A占20/B占30）',
  amLeg.totalCents === 5000 && rLeg.perPersonShare.mA === 2000 && rLeg.perPersonShare.mB === 3000 && rLeg.perPersonShare.mC === 0,
  JSON.stringify({ total: amLeg.totalCents, share: rLeg.perPersonShare }));

// ---------- B2 & B3: Dual pools + effective_from + priority toggle + manual override ----------
const POOLS = [
  { id: 'pp_shared', name: '公用纸库', color: '#ED7D31', default_members: ['mA', 'mC'],
    default_clients: ['DEV-A', 'DEV-C'], effective_from: '', is_fallback: true, status: 'active' },
  { id: 'pp_b', name: '成员B纸库', color: '#548235', default_members: ['mB'],
    default_clients: ['DEV-B'], effective_from: '2026-12-29', is_fallback: false, status: 'active' },
];

// B2: Historical order of mB before effective_from => falls back to pp_shared
baseStore(POOLS, {}, 'member');
const resHist = ctx.paperPoolResolutionForOrder(mkOrder(10, '2026-11-15', '成员B', 'DEV-B', 100));
const resNew = ctx.paperPoolResolutionForOrder(mkOrder(11, '2026-12-29', '成员B', 'DEV-B', 100));
P('B2 生效日前的历史订单自动归入兜底公用纸库（历史不变）',
  resHist.pool && resHist.pool.id === 'pp_shared' && resHist.reason === 'fallback',
  JSON.stringify(resHist));
P('B2 生效日当天及之后的订单自动切入成员B纸库',
  resNew.pool && resNew.pool.id === 'pp_b' && resNew.reason === 'member',
  JSON.stringify(resNew));

// B3: Cross-device order (mA prints on DEV-B on 2026-12-30)
const crossOrd = mkOrder(12, '2026-12-30', '成员A', 'DEV-B', 50);
baseStore(POOLS, {}, 'member');
const resMemPri = ctx.paperPoolResolutionForOrder(crossOrd);
baseStore(POOLS, {}, 'device');
const resDevPri = ctx.paperPoolResolutionForOrder(crossOrd);
P('B3 成员优先模式：成员A发到DEV-B的单默认归公用纸库',
  resMemPri.pool && resMemPri.pool.id === 'pp_shared' && resMemPri.reason === 'member',
  JSON.stringify(resMemPri));
P('B3 设备优先模式：成员A发到DEV-B的单默认归成员B纸库',
  resDevPri.pool && resDevPri.pool.id === 'pp_b' && resDevPri.reason === 'device',
  JSON.stringify(resDevPri));

// Manual override beats effective_from & priority
baseStore(POOLS, { '10': 'pp_b', '12': 'pp_shared' }, 'device');
const resManHist = ctx.paperPoolResolutionForOrder(mkOrder(10, '2026-11-15', '成员B', 'DEV-B', 100));
const resManCross = ctx.paperPoolResolutionForOrder(crossOrd);
P('B3 人工转移永远最高优先（覆盖生效日与设备优先级）',
  resManHist.pool && resManHist.pool.id === 'pp_b' && resManHist.reason === 'manual'
  && resManCross.pool && resManCross.pool.id === 'pp_shared' && resManCross.reason === 'manual',
  JSON.stringify({ resManHist, resManCross }));

// ---------- B4 & B5: Independent FIFO + 4 accounting scenarios + invariants ----------
baseStore(POOLS, { '104': 'pp_b' }, 'member'); // order 104: mA borrows 200 sheets from pp_b!
ctx.STORE.records.expenses = [
  // Old shared lot without paper_pool_id -> auto binds to fallback pp_shared!
  { id: 'lot_old', date: '2026-11-01', item: '老A4纸', kind: 'paper', units: 1000, amount: 100, payer: 'mC' },
  // New lot in pp_shared bought by mA (multi-buyer FIFO in same pool!)
  { id: 'lot_sh2', date: '2027-01-01', item: '公用新纸', kind: 'paper', units: 1000, amount: 200, payer: 'mA', paper_pool_id: 'pp_shared' },
  // Independent lot in pp_b bought by mB
  { id: 'lot_b1', date: '2026-12-29', item: 'B自购纸', kind: 'paper', units: 1000, amount: 100, payer: 'mB', paper_pool_id: 'pp_b' },
];

// Nov 2026: all 3 members use pp_shared (600 sheets total; mB before effective_from!)
const uNov = ctx._usageFromOrders([
  mkOrder(100, '2026-11-10', '成员A', 'DEV-A', 200),
  mkOrder(101, '2026-11-11', '成员B', 'DEV-B', 300),
  mkOrder(102, '2026-11-12', '成员C', 'DEV-C', 100),
]);
// Jan 2027:
// - pp_shared: mA uses 500 + mC uses 100 = 600 sheets -> consumes remaining 400 of lot_old (¥40 -> mC) + 200 of lot_sh2 (¥40 -> mA) = ¥80 total
// - pp_b: mB uses 800 + mA borrowed order #104 (200) + extra 100 (uncovered!) -> 1100 sheets -> consumes all 1000 of lot_b1 (¥100 -> mB), uncovered 100!
const uJan = ctx._usageFromOrders([
  mkOrder(103, '2027-01-05', '成员A', 'DEV-A', 500),
  mkOrder(104, '2027-01-06', '成员A', 'DEV-A', 200), // manually transferred to pp_b!
  mkOrder(105, '2027-01-07', '成员C', 'DEV-C', 100),
  mkOrder(106, '2027-01-08', '成员B', 'DEV-B', 900),
]);
const amJan = ctx.consumableAmort(ctx.STORE.records.expenses, { '2026-11': uNov, '2027-01': uJan }, '2027-01');
const rJan = ctx.calcMonth(ctx.monthFromRecords('2027-01'), { usage: uJan, amort: amJan });

P('B4 公用库双买手 FIFO（400老纸返mC ¥40 + 200新纸返mA ¥40）且互不串库',
  amJan.byBuyer.mC === 4000 && amJan.byBuyer.mA === 4000 && amJan.byBuyer.mB === 10000,
  JSON.stringify(amJan.byBuyer));
P('B4 成员B纸库超用 100 张记入 uncoveredPool["pp_b"]["2027-01"]',
  amJan.uncoveredPool && amJan.uncoveredPool.pp_b && amJan.uncoveredPool.pp_b['2027-01'] === 100,
  JSON.stringify(amJan.uncoveredPool));

// Check exact itemized apportionment:
// pp_shared ¥80 split by mA:500, mC:100 (mB:0!) => mA gets 6667 cents (or 3333+3333=6666), mC gets 1334, mB gets 0!
// pp_b ¥100 split by mA:200, mB:900 (mC:0!) => mA gets 1818 cents, mB gets 8182 cents, mC gets 0!
const bItem = rJan.view.purchaseItems.find(it => it.paperPoolId === 'pp_b');
const shItems = rJan.view.purchaseItems.filter(it => it.paperPoolId === 'pp_shared');
const mBShareInShared = shItems.reduce((s, it) => s + (it.alloc.find(a => a.id === 'mB')?.share || 0), 0);
const mCShareInB = bItem ? (bItem.alloc.find(a => a.id === 'mC')?.share || 0) : -1;
const mAShareInB = bItem ? (bItem.alloc.find(a => a.id === 'mA')?.share || 0) : -1;
P('B5 逐笔分摊：未用公用库的成员B在公用库应摊 ¥0，未用B库的成员C在B库应摊 ¥0',
  mBShareInShared === 0 && mCShareInB === 0 && mAShareInB === Math.round(10000 * 200 / 1100),
  JSON.stringify({ mBShareInShared, mCShareInB, mAShareInB }));

// Self-buy self-use test (mB buys and only mB uses pp_b => net[mB] === 0!)
baseStore(POOLS, {}, 'member');
ctx.STORE.records.expenses = [
  { id: 'lot_self', date: '2027-02-01', item: 'B自购', kind: 'paper', units: 1000, amount: 100, payer: 'mB', paper_pool_id: 'pp_b' },
  { id: 'lot_pub', date: '2027-02-01', item: '公用购', kind: 'paper', units: 1000, amount: 100, payer: 'mC', paper_pool_id: 'pp_shared' },
];
const uFeb = ctx._usageFromOrders([
  mkOrder(201, '2027-02-05', '成员A', 'DEV-A', 300),
  mkOrder(202, '2027-02-06', '成员C', 'DEV-C', 100),
  mkOrder(203, '2027-02-07', '成员B', 'DEV-B', 500),
]);
const amFeb = ctx.consumableAmort(ctx.STORE.records.expenses, { '2027-02': uFeb }, '2027-02');
const rFeb = ctx.calcMonth(ctx.monthFromRecords('2027-02'), { usage: uFeb, amort: amFeb });
const sumNet = rFeb.net.mA + rFeb.net.mB + rFeb.net.mC;
const sumBook = rFeb.bookPL.mA + rFeb.bookPL.mB + rFeb.bookPL.mC;
const sumActual = rFeb.actualPL.mA + rFeb.actualPL.mB + rFeb.actualPL.mC;
const teamPL = rFeb.totalInc - rFeb.totalExp - rFeb.depTotal;
P('B5 自买自用：成员B建议转账净额为 0，账面盈亏如实记 -¥50；成员A补给成员C ¥30',
  rFeb.net.mB === 0 && rFeb.bookPL.mB === -5000 && rFeb.net.mA === -3000 && rFeb.net.mC === 3000,
  JSON.stringify({ net: rFeb.net, bookPL: rFeb.bookPL }));
P('B5 三条全局恒等式严格守恒（Σnet≡0, ΣbookPL≡ΣactualPL≡Π）',
  sumNet === 0 && sumBook === teamPL && sumActual === teamPL,
  JSON.stringify({ sumNet, sumBook, sumActual, teamPL }));

// ---------- B6: Lightweight waste paper per pool ----------
baseStore(POOLS, {}, 'member');
ctx.STORE.config.waste_paper = { '2027-03': { mB: 40 } }; // mB manual waste 40; mA auto-estimated 25 from failed order
const uMar = ctx._usageFromOrders([
  mkOrder(301, '2027-03-05', '成员A', 'DEV-A', 100, 'sent'),
  mkOrder(302, '2027-03-06', '成员A', 'DEV-A', 25, 'failed'),
  mkOrder(303, '2027-03-07', '成员B', 'DEV-B', 200, 'sent'),
  mkOrder(304, '2027-03-08', '成员B', 'DEV-B', 10, 'failed'),
]);
ctx._applyWasteToUsage(uMar, '2027-03');
// Re-apply to verify idempotency
ctx._applyWasteToUsage(uMar, '2027-03');
P('B6 废纸按纸库扣减且幂等：mA自动预估25扣入公用库、mB手填40扣入B库',
  uMar.sheetsByDayPool['pp_shared|2027-03-31'] === 25
  && uMar.sheetsByDayPool['pp_b|2027-03-31'] === 40
  && uMar.wastePoolOfMember.mB === 'pp_b'
  && uMar.wastePoolOfMember.mA === 'pp_shared',
  JSON.stringify({ dayPool: uMar.sheetsByDayPool, wpm: uMar.wastePoolOfMember }));

// ---------- B7: Zero-lot paper pool uncovered warning ----------
baseStore(POOLS, { '402': 'pp_b' }, 'member');
ctx.STORE.records.expenses = [
  { id: 'lot_pub_dec', date: '2026-12-01', item: '公用A4纸', kind: 'paper', units: 1000, amount: 100, payer: 'mC', paper_pool_id: 'pp_shared' },
];
const ordsDec = [
  mkOrder(401, '2026-12-10', '成员A', 'DEV-A', 200),
  mkOrder(402, '2026-12-15', '成员B', 'DEV-B', 384), // transferred to pp_b which has ZERO lots!
];
const uDec = ctx._usageFromOrders(ordsDec);
const amDec = ctx.consumableAmort(ctx.STORE.records.expenses, { '2026-12': uDec }, '2026-12');
amDec.state = 'ready';
const mDec = ctx.monthFromRecords('2026-12');
const rDec = ctx.calcMonth(mDec, { usage: uDec, amort: amDec });
rDec.amort = amDec;
const secHtml = ctx.consumableAmortSectionHTML(rDec, mDec);
P('B7 零批次纸库产生用纸时记入 uncoveredPool 并输出摊销警告（不影响公用库计费）',
  amDec.uncoveredPool && amDec.uncoveredPool.pp_b && amDec.uncoveredPool.pp_b['2026-12'] === 384
  && amDec.totalCents === 2000
  && secHtml.includes('纸库「成员B纸库」本月有 384 张用纸没有对应库存'),
  JSON.stringify({ uncov: amDec.uncoveredPool, total: amDec.totalCents, hasWarn: secHtml.includes('成员B纸库') }));

console.log(JSON.stringify(results));
"""


def run_vm(mut=""):
    res = subprocess.run(
        ["node", "-e", VM_HARNESS, HTML, mut],
        capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=30
    )
    if res.returncode != 0:
        raise RuntimeError(f"node failed (mut={mut}): {res.stderr[:500]}")
    import json
    lines = [ln for ln in res.stdout.splitlines() if ln.strip()]
    return json.loads(lines[-1])


print("\n=== B. Node VM 逻辑实测 ===")
base_results = run_vm("")
for r in base_results:
    check(r["name"], r["ok"], r["detail"])

print("\n=== C. 变异自证（破坏任意核心环节必须转红）===")
MUTATIONS = [
    ("break_effective_from", "B2 生效日前的历史订单自动归入兜底公用纸库（历史不变）"),
    ("break_manual_priority", "B3 人工转移永远最高优先（覆盖生效日与设备优先级）"),
    ("break_device_priority", "B3 设备优先模式：成员A发到DEV-B的单默认归成员B纸库"),
    ("break_pool_bucket", "B4 公用库双买手 FIFO（400老纸返mC ¥40 + 200新纸返mA ¥40）且互不串库"),
    ("break_pool_weight", "B5 逐笔分摊：未用公用库的成员B在公用库应摊 ¥0，未用B库的成员C在B库应摊 ¥0"),
    ("break_zero_lot_uncovered", "B7 零批次纸库产生用纸时记入 uncoveredPool 并输出摊销警告（不影响公用库计费）"),
]
for mut_name, expected_fail in MUTATIONS:
    mr = run_vm(mut_name)
    hit = next((x for x in mr if x["name"] == expected_fail), None)
    check(f"C 变异 {mut_name} → 对应判据转红", hit is not None and not hit["ok"],
          f"got={hit}")

print("\n" + "=" * 64)
print("多纸库管理（v7.51）验收: " + ("全部通过 ✅" if ok_all else "存在失败 ❌"))
sys.exit(0 if ok_all else 1)
