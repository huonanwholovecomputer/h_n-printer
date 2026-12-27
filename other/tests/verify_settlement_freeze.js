#!/usr/bin/env node
/**
 * verify_settlement_freeze.js —— 月结冻结（records.settled）验收
 * （docs/开发计划_结算区间与月结冻结_2026-12-03.md §5.2）
 *
 * 钉住：
 *   F1 冻结后改采购 / 改代收，calcMonth 仍然返回**快照**里的数字（不是重算值）；
 *   F2 返回的是深拷贝：调用方改返回值不会写脏已冻结的快照；
 *   F3 未冻结的相邻月份照常实时重算（冻结只锁那一个月）；
 *   F4 「冻结后被改动」检测：采购/代收/转账/成员/分摊口径变了 → inputs 标记 + 人话说明；
 *      区间变了 → period 标记；用量只是重取（fetchedAt 变了、数字没变）不报，数字真变了才报；
 *   F5 重新开启（删掉 settled）后回到实时口径，新数据立刻进账；
 *   F6 变异的自证：把 calcMonth 的冻结读取删掉 ⇒ F1 必须转红。
 *
 * 环境：纯 node + vm（不启浏览器、不发任何网络请求）。
 */
const fs = require('fs');
const vm = require('vm');
const path = require('path');

const HTML = process.argv[2] || path.join(__dirname, '..', '..', 'local_print_tool', 'finance', 'settlement.html');
const SRC = fs.readFileSync(HTML, 'utf8');

const scripts = [...SRC.matchAll(/<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)<\/script>/g)].map(m => m[1]);
const JS = scripts.join('\n;\n');

const results = [];
const P = (n, c, d) => results.push([n, !!c, d == null ? '' : String(d)]);

function defOf(name) {
  const at = JS.indexOf('function ' + name + '(');
  if (at < 0) return '';
  let i = JS.indexOf('{', at), depth = 0;
  for (let j = i; j < JS.length; j++) {
    if (JS[j] === '{') depth++;
    else if (JS[j] === '}') { depth--; if (!depth) return JS.slice(at, j + 1); }
  }
  return '';
}

const MEMBERS = [{ id: 'ma', name: '成员A', color: '#4472C4' }, { id: 'mb', name: '成员B', color: '#548235' }];

/* 用「数据模型 → calcMonth」整段（含区间工具 / 冻结读取 / 摊销）+ 冻结指纹两函数建沙箱 */
function buildSandbox(src) {
  const sb = {
    console: { log() {}, warn() {}, error() {} },
    Math, JSON, Object, Array, String, Number, Boolean, Date, RegExp, Error, Promise,
    Set, Map, isNaN, isFinite, parseFloat, parseInt, encodeURIComponent, decodeURIComponent,
    DEFAULT_MEMBERS: MEMBERS, DEFAULT_SCORE_CAP: 15, DEFAULT_RATE: 0.05,
    PASSWORD_KEYS: ['score', 'expense', 'income', 'transfer', 'settings', 'auth', 'orderprinter'],
    DEFAULT_PASSWORDS: {},
    DEFAULT_PRICING: { simplex_price: 0.2, duplex_price: 0.3, cover_page_price: 0.1,
                       delivery_percentages: {}, urgency_prices: {} },
    FINANCE_MODE: 'local', STORE: null, _authDevices: null,
  };
  vm.createContext(sb);
  const start = src.indexOf('function migrateConfig(data)');
  const end = src.indexOf('/* ==================== 保存 ====================');
  if (start < 0 || end <= start) { console.log('[FAIL] 切不出「数据模型 → 保存」区段（源码结构变了）'); process.exit(3); }
  let snippet = src.slice(start, end);
  snippet += '\n' + defOf('monthInputsFingerprint');
  snippet += '\n' + defOf('frozenDriftOf');
  snippet += '\n' + defOf('_usageDriftKey');
  snippet += "\nfunction getMembers() { return DEFAULT_MEMBERS.slice(); }";
  snippet += "\nfunction getPurchaseBasis() { return (STORE.config && STORE.config.purchaseBasis) || 'usage'; }";
  snippet += "\nfunction usageOfMonth(key) { return (STORE.config && STORE.config.__u && STORE.config.__u[key]) || null; }";
  vm.runInContext(snippet, sb);
  return sb;
}

function store2(records, extraCfg) {
  const cfg = Object.assign({ investRate: 0.05, scoreCap: 15, passwords: {}, members: MEMBERS,
                              printers: [], purchaseBasis: 'equal', periods: {} }, extraCfg || {});
  return { config: cfg,
           records: Object.assign({ expenses: [], income: [], scores: [], transfers: [], settled: {} }, records || {}),
           notes: {}, meta: { version: 0 } };
}

const PERIODS = {
  '2026-09': { start: '2026-08-24', end: '2026-09-24' },
  '2026-10': { start: '2026-09-25', end: '2026-10-22' },
  '2026-11': { start: '2026-10-23', end: '2026-11-24' },
};

/* 10 月：纸 ¥40（采购人 ma）+ 代收 ma ¥100 + mb ¥60；11 月：纸 ¥20 */
function baseRecords() {
  return {
    expenses: [
      { id: 'e1', date: '2026-10-02', item: 'A4 纸', amount: 40, payer: 'ma', kind: 'paper', units: 100 },
      { id: 'e2', date: '2026-11-02', item: 'A4 纸', amount: 20, payer: 'mb', kind: 'paper', units: 50 },
    ],
    income: [
      { id: 'i1', date: '2026-10-05', memberId: 'ma', amount: 100 },
      { id: 'i2', date: '2026-10-06', memberId: 'mb', amount: 60 },
    ],
    scores: [],
    transfers: [],
    settled: {},
  };
}

function fresh(src) {
  const sb = buildSandbox(src);
  sb.STORE = store2(baseRecords(), { periods: JSON.parse(JSON.stringify(PERIODS)) });
  vm.runInContext('currentKey = "2026-10";', sb);
  return sb;
}

/* 模拟 settleMonth：把当前的实时结果冻成快照（与产品代码同一份字段形状） */
function freeze(sb, key) {
  vm.runInContext(`
    (function () {
      var _r = calcMonth(monthFromRecords('${key}'));
      var _u = { fetchedAt: 'T1', pages: 10, sheets: 8, orders: 2 };
      STORE.records.settled['${key}'] = { at: '2026-12-03T00:00:00Z', by: 'test', snapshot: {
        period: (function () { var p = periodRangeOf('${key}'); return { key: '${key}', label: labelOf('${key}'), start: p.start, end: p.end }; })(),
        inputs: monthInputsFingerprint('${key}'),
        usage: _u,
        amort: null,
        result: JSON.parse(JSON.stringify(_r))
      } };
    })();
  `, sb);
}

const MUT = {
  'no-freeze': (src) => {
    const re = /var _frzSnap = settledSnapshotOf\(m && m\.key\);/;
    if (!re.test(src)) throw new Error('变异失败：没找到 calcMonth 的冻结读取行');
    return src.replace(re, 'var _frzSnap = null;');
  },
};

let MUTATE = null;
const curSrc = () => (MUTATE ? MUT[MUTATE](SRC) : SRC);

/* ═════════ F1-F5：正常源码 ═════════ */
const sb = fresh(curSrc());
const S = (code) => vm.runInContext(code, sb);

const base10 = S("calcMonth(monthFromRecords('2026-10'))");
P('F0 前置：10 月实时算出有效采购 ¥40、代收合计 ¥160（金额单位是分）',
  base10.totalExp === 4000 && base10.totalInc === 16000,
  'totalExp=' + base10.totalExp + ' totalInc=' + base10.totalInc);

freeze(sb, '2026-10');
P('F1a 冻结后 isMonthSettled 为真，settledSnapshotOf 拿到快照',
  S("isMonthSettled('2026-10') === true") && S("!!settledSnapshotOf('2026-10')"),
  S("isMonthSettled('2026-10')"));

/* 冻结后补一笔记账 + 改一笔代收：这是现场最常见的事（月底才发现有张纸没记） */
S("STORE.records.expenses.push({ id: 'e9', date: '2026-10-10', item: '补记 A4 纸', amount: 30, payer: 'ma', kind: 'paper', units: 50 });");
S("STORE.records.income.push({ id: 'i9', date: '2026-10-12', memberId: 'ma', amount: 999 });");
const after10 = S("calcMonth(monthFromRecords('2026-10'))");
P('F1b 冻结后补采购 / 补代收，calcMonth 仍返回快照里的数字（采购 ¥40 / 代收 ¥160 不变）',
  after10.totalExp === 4000 && after10.totalInc === 16000,
  'totalExp=' + after10.totalExp + ' totalInc=' + after10.totalInc);
P('F1c 快照的数字与冻结那一刻逐项一致（totalExp / totalInc / net / memberCount）',
  after10.totalExp === base10.totalExp && after10.totalInc === base10.totalInc
  && JSON.stringify(after10.net) === JSON.stringify(base10.net)
  && after10.memberCount === base10.memberCount,
  ['exp', after10.totalExp, base10.totalExp, 'inc', after10.totalInc, base10.totalInc,
   'net', JSON.stringify(after10.net), JSON.stringify(base10.net),
   'mc', after10.memberCount, base10.memberCount].join('/'));

/* F2 深拷贝 */
S("var _ret = calcMonth(monthFromRecords('2026-10')); _ret.totalInc = 12345; _ret.members[0].name = '被改脏';");
P('F2 返回的是深拷贝：改返回值不会写脏已冻结的快照',
  S("settledSnapshotOf('2026-10').totalInc") === 16000
  && S("settledSnapshotOf('2026-10').members[0].name") !== '被改脏',
  S("settledSnapshotOf('2026-10').totalInc") + '/' + S("settledSnapshotOf('2026-10').members[0].name"));

/* F3 相邻月份照常实时 */
const base11 = S("calcMonth(monthFromRecords('2026-11'))");
S("STORE.records.expenses.push({ id: 'e10', date: '2026-11-10', item: '11 月补纸', amount: 15, payer: 'mb', kind: 'paper', units: 20 });");
const after11 = S("calcMonth(monthFromRecords('2026-11'))");
P('F3 未冻结的相邻月份照常实时重算（11 月补了一笔记账后采购额变大）',
  base11.totalExp === 2000 && after11.totalExp === 3500,
  base11.totalExp + ' → ' + after11.totalExp);

/* F4 漂移检测 */
const drift = S("frozenDriftOf('2026-10')");
P('F4a 冻结后改采购 / 代收 ⇒ inputs 标记 + 一条人话说明',
  drift && drift.inputs === 1 && drift.rows.length >= 1,
  drift ? JSON.stringify(drift.rows) : 'null');
P('F4b 未冻结的月份没有漂移对象（返回 null，横幅不该出现在活的月份上）',
  S("frozenDriftOf('2026-11') === null"));

S("STORE.config.periods['2026-10'] = { start: '2026-09-26', end: '2026-10-25' }; _periodSig = null; _periodListCache = [];");
const drift2 = S("frozenDriftOf('2026-10')");
P('F4c 冻结后改结算区间 ⇒ period 标记（横幅要能说「区间被改成 …」）',
  drift2 && drift2.period === 1 && drift2.rows.some(function (x) { return x.indexOf('区间') >= 0; }),
  drift2 ? JSON.stringify(drift2.rows) : 'null');

S("STORE.config.__u = { '2026-10': { fetchedAt: 'T2', pages: 10, sheets: 8, orders: 2 } };");
const drift3 = S("frozenDriftOf('2026-10')");
P('F4d 冻结后只重新取数（fetchedAt 变了、用量数字没变）⇒ 不算漂移',
  drift3 && drift3.usage === 0
  && !drift3.rows.some(function (x) { return x.indexOf('用量汇总') >= 0; }),
  JSON.stringify(drift3));
S("STORE.config.__u = { '2026-10': { fetchedAt: 'T3', pages: 11, sheets: 8, orders: 2 } };");
P('F4e 冻结后用量汇总真变了（页数 10 → 11）⇒ usage 标记 + 说明',
  S("frozenDriftOf('2026-10').usage") === 1
  && S("frozenDriftOf('2026-10').rows.some(function (x) { return x.indexOf('用量汇总') >= 0; })"),
  JSON.stringify(S("frozenDriftOf('2026-10')")));

/* F5 重新开启 */
S("delete STORE.records.settled['2026-10'];");
const reopened = S("calcMonth(monthFromRecords('2026-10'))");
P('F5 重新开启后回到实时口径：补记的 ¥30 采购立刻进账（¥70），代收含补记的 ¥999',
  reopened.totalExp === 7000 && reopened.totalInc === 115900,
  reopened.totalExp + ' / ' + reopened.totalInc);
P('F5b 重新开启后 isMonthSettled 为假、漂移对象消失',
  S("isMonthSettled('2026-10') === false") && S("frozenDriftOf('2026-10') === null"));

/* F6 冻结月不再受「摊销重算」影响：快照里 amount 字段就是定稿值 */
P('F6 快照冻结的是「已定稿的结果」，不是引用（同一 key 反复取都是同一份数字）',
  (function () {
    const s2 = fresh(curSrc());
    freeze(s2, '2026-10');
    const a = vm.runInContext("calcMonth(monthFromRecords('2026-10')).totalExp", s2);
    vm.runInContext("STORE.records.expenses.length = 0;", s2);
    const b = vm.runInContext("calcMonth(monthFromRecords('2026-10')).totalExp", s2);
    return a === b && a === 4000;
  })());

/* ═════════ F7：变异自证 ═════════ */
{
  let mutantOk = false, err = '';
  try {
    const s2 = fresh(curSrc());
    // 先在**未变异**的沙箱里冻结一份快照（否则变异后连快照都读不出来）
    freeze(s2, '2026-10');
    const frozen = s2.STORE.records.settled['2026-10'];
    MUTATE = 'no-freeze';
    const s3 = buildSandbox(curSrc());
    MUTATE = null;
    s3.STORE = store2(baseRecords(), { periods: JSON.parse(JSON.stringify(PERIODS)) });
    s3.STORE.records.settled = JSON.parse(JSON.stringify({ '2026-10': frozen }));
    s3.STORE.records.expenses.push({ id: 'e9', date: '2026-10-10', item: '补记', amount: 30, payer: 'ma', kind: 'paper', units: 50 });
    const out = vm.runInContext("calcMonth(monthFromRecords('2026-10')).totalExp", s3);
    mutantOk = out !== 4000;   // 变异后必须**不**返回快照
    err = 'totalExp=' + out;
  } catch (e) { err = String(e).slice(0, 200); }
  P('F7 变异自证：删掉 calcMonth 的冻结读取 ⇒ 冻结月被重算（F1 会红）', mutantOk, err);
}

/* ═════════ 汇总 ═════════ */
let bad = 0;
for (const [n, ok, d] of results) {
  if (ok) console.log('[OK] ' + n);
  else { bad++; console.log('[FAIL] ' + n + (d ? '  -- ' + d : '')); }
}
console.log('\n' + (results.length - bad) + '/' + results.length + ' passed');
process.exit(bad ? 1 : 0);
