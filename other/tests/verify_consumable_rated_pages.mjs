#!/usr/bin/env node
/**
 * verify_consumable_rated_pages.mjs —— 覆盖率 P4 验收（硒鼓额定页数 / 等效页摊销 / 差额清单）
 *
 * 钉住 docs/开发计划_覆盖率采集与理论页数耗材口径_2026-12-02.md §7 的判据：
 *   A1 硒鼓分母 = 商家标称额定页数 rated_pages（覆盖率 5% 时），旧数据缺字段回落到 units 并标待复核；
 *   A2 分子 = 等效页 equiv5（覆盖率实测折算）：本月摊销 = round(价格 × 本月等效页 / rated_pages)，逐分精确；
 *   A3 同一份数据算两遍逐分相同（重算确定性），且 m.transfers 不被改写；
 *   A4 与旧口径（分母 = 物理页）的差额单列在 coverageAdjust —— 历史金额变动可见、不静默；
 *   A5 无覆盖率数据的页按 1 页 = 1 等效页估算，标「含估算」；
 *   A6 变异自证：分母改回 units ⇒ 本月摊销立刻等于旧口径、差额清单为空（验收能红）。
 *   B1-B5 台账 UI：理论 · 覆盖率 5% 时 / 待复核标签 / ¥x/等效页 / 剩余 ≈ 张 / 差额横幅。
 *
 * 环境：只打本地桩（127.0.0.1），绝不发外网请求。
 */
import { createRequire } from 'node:module';
import http from 'node:http';
import fs from 'node:fs';
import path from 'node:path';

const require_ = createRequire(import.meta.url);
const { chromium } = require_('C:/Users/Administrator/.cache/codex-runtimes/codex-primary-runtime/dependencies/node/node_modules/playwright');

const ROOT = path.resolve(import.meta.dirname, '..', '..');
const FINANCE = path.join(ROOT, 'local_print_tool', 'finance');
const SRC = fs.readFileSync(path.join(FINANCE, 'settlement.html'), 'utf8');

const now = new Date();
const CUR = new Date(now.getFullYear(), now.getMonth(), 1);
const CUR_MONTH = `${CUR.getFullYear()}-${String(CUR.getMonth() + 1).padStart(2, '0')}`;
const PURCHASE_DAY = `${CUR_MONTH}-05`;
const DAY1 = `${CUR_MONTH}-06`;
const DAY2 = `${CUR_MONTH}-07`;
const FIRST_OF_MONTH = `${CUR_MONTH}-01`;

/* 夹具：硒鼓 ¥100、旧口径 units=1600（猜的）、复核后 rated_pages=2000（覆盖率 5% 时）
   本月用量：订单1 200 物理页全有覆盖率、等效 10 页；订单2 200 页未采集（按 1:1 估算）。
   ⇒ 分子 210 等效页；新口径 10000×210/2000 = 1050 分；旧口径 10000×210/1600 = 1313 分；
      差额 −263 分（新口径付得更慢，因为鼓比原以为的耐打）。 */
const STORE = {
  config: {
    investRate: 0.05, scoreCap: 15, passwords: {},
    members: [{ id: 'ma', name: '成员A', color: '#4472C4' }, { id: 'mb', name: '成员B', color: '#548235' }],
    orderPrinterMap: {}, purchaseBasis: 'usage',
    printers: [{ id: '101', name: 'HP LaserJet 1020', status: 'active' }],
  },
  records: {
    expenses: [
      { id: 'e1', date: PURCHASE_DAY, item: '硒鼓 CF248A', amount: 100, payer: 'ma', kind: 'toner',
        units: 1600, rated_pages: 2000, rated_pages_source: 'manual', ref_coverage: 5, printer_id: '101' },
      /* 迁移来的旧行：没有 rated_pages ⇒ 回落 units 并标「待复核」 */
      { id: 'e2', date: PURCHASE_DAY, item: '旧鼓（迁移）', amount: 80, payer: 'mb', kind: 'toner',
        units: 800, printer_id: '101' },
    ],
    income: [{ id: 'i1', date: FIRST_OF_MONTH, memberId: 'ma', amount: 100 }],
    transfers: [{ id: 't1', date: FIRST_OF_MONTH, from: 'ma', to: 'mb', amount: 10 }],
    scores: [], wastePaper: {},
  },
  notes: {}, meta: { version: 2 },
};

const ORDERS = [
  { order_id: 'o1', order_number: 'HN-1', created_at: `${DAY1} 10:00:00`, openid: 'local', owner_name: '成员A',
    files: [{ status: 'sent', total_pages: 200, total_sheets: 200, effective_pages: 200, page_count: 200,
              copies: 1, duplex: 'off', total_price: 60, file_name: 'a.pdf',
              coverage_pages: 200, coverage_equiv: 10, coverage_avg: 5, coverage_source: 'gdi' }] },
  { order_id: 'o2', order_number: 'HN-2', created_at: `${DAY2} 10:00:00`, openid: 'local', owner_name: '成员B',
    files: [{ status: 'sent', total_pages: 200, total_sheets: 200, effective_pages: 200, page_count: 200,
              copies: 1, duplex: 'off', total_price: 60, file_name: 'b.pdf' }] },
];

let MUTATE = null;
function makeHtml(mutate) {
  if (!mutate) return SRC;
  if (mutate === 'denom-units') {
    const re = /var denom = kind === 'toner' \? lot\.ratedPages : lot\.units;/;
    if (!re.test(SRC)) throw new Error('变异失败：没找到 denom 计算（源码格式变了？）');
    return SRC.replace(re, "var denom = kind === 'toner' ? lot.units : lot.units;");
  }
  throw new Error('未知变异: ' + mutate);
}

const json = (res, obj) => { res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' }); res.end(JSON.stringify(obj)); };

const server = http.createServer((req, res) => {
  const u = new URL(req.url, 'http://127.0.0.1');
  const p = decodeURIComponent(u.pathname);
  if (!p.startsWith('/api/')) {
    if (p === '/' || p === '/settlement.html') {
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' });
      return res.end(makeHtml(MUTATE));
    }
    const file = path.join(FINANCE, p.replace(/^\//, ''));
    if (!fs.existsSync(file)) { res.writeHead(404); return res.end('not found'); }
    res.writeHead(200, { 'Content-Type': 'application/octet-stream' });
    return res.end(fs.readFileSync(file));
  }
  if (p === '/api/health') return json(res, { success: true, cloud: true });
  if (p === '/api/local/finance_auth/status') {
    return json(res, { success: true, modules: {}, needs_setup: [],
                       session: { active: false, modules: [], expires_in: 0 }, session_ttl: 1800,
                       read_only: false, integrity: 'ok' });
  }
  if (p === '/api/proxy/finance/config') {
    if (req.method === 'POST') { res.writeHead(200); res.end('{"success":true,"server_version":3}'); return; }
    return json(res, { success: true, data: STORE });
  }
  if (p === '/api/proxy/pricing') return json(res, { success: true, data: { simplex_price: 0.3, duplex_price: 0.4, cover_page_price: 0.1, delivery_percentages: {}, urgency_prices: {} } });
  if (p === '/api/proxy/admin/statistics/months') return json(res, { success: true, data: { months: [{ month: CUR_MONTH }] } });
  if (p === '/api/proxy/admin/statistics/revenue') {
    const start = u.searchParams.get('start_date') || '';
    const end = u.searchParams.get('end_date') || '';
    const orders = ORDERS.filter((o) => { const d = o.created_at.slice(0, 10); return d >= start && d <= end; });
    return json(res, { success: true, data: { period: {}, revenue_summary: {}, by_user: [], orders } });
  }
  if (p === '/api/proxy/printer/devices') return json(res, { success: true, devices: [] });
  if (p === '/api/local/device') return json(res, { success: true, device: { client_id: 'R7000-1', device_name: 'R7000-AHP10', take_orders: false } });
  if (p === '/api/local/data') return json(res, { success: true, data: null });
  if (p === '/api/local/bindings') return json(res, { success: true, data: {} });
  return json(res, { success: true, data: null });
});

const port = await new Promise((r) => server.listen(0, '127.0.0.1', () => r(server.address().port)));
const browser = await chromium.launch({ args: [`--explicitly-allowed-ports=${port}`] });

const results = [];
const chk = (name, cond, detail) => results.push([name, !!cond, detail === undefined ? '' : String(detail)]);

async function openPage(mutate) {
  MUTATE = mutate || null;
  const ctx = await browser.newContext({ viewport: { width: 1500, height: 1100 }, colorScheme: 'light', deviceScaleFactor: 1.2 });
  const page = await ctx.newPage();
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e)));
  page.on('console', (m) => { if (m.type() === 'error') errors.push('console: ' + m.text()); });
  await page.goto(`http://127.0.0.1:${port}/settlement.html`, { waitUntil: 'load' });
  await page.waitForTimeout(1300);
  return { ctx, page, errors };
}

/* ───────────── 正常源码 ───────────── */
{
  const { ctx, page, errors } = await openPage(null);

  const logic = await page.evaluate(() => {
    const out = {};
    const e1 = STORE.records.expenses.find(x => x.id === 'e1');
    const e2 = STORE.records.expenses.find(x => x.id === 'e2');
    out.rated1 = expenseRatedPages(e1);
    out.ref1 = expenseRefCoverage(e1);
    out.rated2 = expenseRatedPages(e2);         // 迁移行回落 units
    const purchases = STORE.records.expenses.filter(isConsumableExpense);
    /* 与页面同一条取数路径：calcMonthWithUsage 才会挂上 amort（渲染用的就是它） */
    const trBefore = JSON.stringify(STORE.records.transfers);
    const r1 = calcMonthWithUsage(currentKey);
    const r2 = calcMonthWithUsage(currentKey);
    out.transferUntouched = JSON.stringify(STORE.records.transfers) === trBefore;
    const am = r1.amort || {};
    const lot1 = (am.lots || []).find(x => x.id === 'e1');
    const lot2 = (am.lots || []).find(x => x.id === 'e2');
    out.am = {
      state: am.state,
      lot1: lot1 && { ratedPages: lot1.ratedPages, units: lot1.units, source: lot1.ratedSource,
                      usedUnits: lot1.usedUnits, monthCents: lot1.monthCents, remainingUnits: lot1.remainingUnits,
                      unitYuan: lot1.unitYuan, estimatedUnits: lot1.estimatedUnits },
      lot2: lot2 && { ratedPages: lot2.ratedPages, source: lot2.ratedSource },
      adjust: am.coverageAdjust && { count: am.coverageAdjust.count, total: am.coverageAdjust.total,
                                    items: (am.coverageAdjust.items || []).map(x => ({ id: x.id, cents: x.cents, legacy: x.legacy, diff: x.diff, estimated: x.estimated })) },
      totalCents: am.totalCents,
      usage: (r1.amort || {}).estim === undefined ? null : null,
    };
    /* 重算确定性：两次调用结果逐字段相同 */
    out.deterministic = JSON.stringify((r1.amort || {}).lots) === JSON.stringify((r2.amort || {}).lots);
    out.transfers = trBefore;
    out.purchases = purchases.length;
    return out;
  });

  chk('A1 硒鼓分母取 rated_pages（2000），不是旧 units（1600）', logic.am.lot1 && logic.am.lot1.ratedPages === 2000 && logic.am.lot1.units === 1600, JSON.stringify(logic.am));
  chk('A1b 迁移行缺 rated_pages 时回落到 units 且标待复核（来源 units）', logic.rated2 === 800 && logic.am.lot2 && logic.am.lot2.source === 'units', JSON.stringify(logic.am.lot2));
  chk('A1c 复核过的行来源是 manual（不显示待复核）', logic.am.lot1 && logic.am.lot1.source === 'manual');
  chk('A2 本月摊销 = round(10000 × 210 ÷ 2000) = 1050 分（不是 1313）', logic.am.lot1 && logic.am.lot1.monthCents === 1050, logic.am.lot1 && logic.am.lot1.monthCents);
  chk('A2b 分子是等效页 210（200 实测等效 10 + 200 页未采集按 1:1 估算）', logic.am.lot1 && logic.am.lot1.usedUnits === 210, logic.am.lot1 && logic.am.lot1.usedUnits);
  chk('A2c 单价 ¥0.0500/等效页（100 ÷ 2000）', logic.am.lot1 && Math.abs(logic.am.lot1.unitYuan - 0.05) < 1e-9);
  chk('A3 同一数据重算两遍逐字段相同', logic.deterministic === true);
  chk('A3b 重算不改写 m.transfers（重算前后逐字节相同）', logic.transferUntouched === true);
  chk('A4 差额清单与旧口径对得上：1313 − 1050 = 263 分', logic.am.adjust && logic.am.adjust.count === 1
    && logic.am.adjust.items[0].cents === 1050 && logic.am.adjust.items[0].legacy === 1313
    && logic.am.adjust.items[0].diff === -263, JSON.stringify(logic.am.adjust));
  chk('A4b 差额合计 = 各笔差额之和（−263）', logic.am.adjust && logic.am.adjust.total === -263, logic.am.adjust && logic.am.adjust.total);
  chk('A5 未采集的那单被标为估算', !!(logic.am.adjust && logic.am.adjust.items[0] && logic.am.adjust.items[0].estimated === true), JSON.stringify(logic.am.adjust && logic.am.adjust.items));

  /* UI */
  const ui = await page.evaluate(() => {
    const root = document.querySelector('#consumableSection');
    const text = root ? root.textContent.replace(/\s+/g, ' ') : '';
    const lotRow = Array.from(document.querySelectorAll('#consumableSection table tbody tr'))
      .map(tr => tr.textContent.replace(/\s+/g, ' '));
    const banner = document.querySelector('#consumableSection .cov-adjust-banner');
    return {
      hasSection: !!root,
      text,
      rows: lotRow,
      banner: banner ? banner.textContent.replace(/\s+/g, ' ') : '',
    };
  });
  chk('B1 台账出现硒鼓行（rated_pages 折算）', /等效页/.test(ui.text) && /CF248A/.test(ui.text), ui.text.slice(0, 200));
  chk('B2 标注「理论 · 覆盖率 5% 时」', /理论 · 覆盖率 5% 时/.test(ui.text));
  chk('B3 单价按「¥x/等效页」显示', /\/等效页/.test(ui.text), (ui.rows.find(r => /CF248A/.test(r)) || '').slice(0, 220));
  chk('B4 迁移行带「待复核」标签', /待复核/.test(ui.text));
  chk('B5 剩余量给「≈ 张（按当前覆盖率）」', /剩余 ≈ [\d,]+ 等效页 ≈ [\d,]+ 张/.test(ui.text), (ui.rows.find(r => /CF248A/.test(r)) || '').slice(0, 260));
  chk('B6 差额横幅写明较旧口径的变动（−¥2.63）', /较旧口径/.test(ui.banner) && /2\.63/.test(ui.banner), ui.banner.slice(0, 260));
  chk('B7 全程零 JS 异常', errors.length === 0, errors.slice(0, 3).join(' | '));
  await ctx.close();
}

/* ───────────── 变异：分母改回 units ───────────── */
{
  const { ctx, page, errors } = await openPage('denom-units');
  const mut = await page.evaluate(() => {
    const r = calcMonthWithUsage(currentKey);
    const am = r.amort || {};
    const lot1 = (am.lots || []).find(x => x.id === 'e1');
    return { monthCents: lot1 && lot1.monthCents, adjust: am.coverageAdjust && am.coverageAdjust.count };
  });
  chk('A6 变异「分母 = units」后本月摊销回到旧口径 1313 分（验收能红）', mut.monthCents === 1313, mut.monthCents);
  chk('A6b 变异后差额清单为空（新口径特性消失）', mut.adjust === 0, mut.adjust);
  chk('A6c 变异页面无 JS 异常', errors.length === 0, errors.slice(0, 3).join(' | '));
  await ctx.close();
}

await browser.close();
server.close();

const fails = results.filter(r => !r[1]);
for (const [name, ok, detail] of results) console.log(`[${ok ? 'PASS' : 'FAIL'}] ${name}${detail ? '  -- ' + detail : ''}`);
console.log('\n' + '='.repeat(60));
console.log(`已跑断言 ${results.length} 项，失败 ${fails.length} 项`);
if (fails.length) { console.log('硒鼓额定页数/等效页摊销验收：失败 ❌'); process.exit(1); }
console.log('硒鼓额定页数/等效页摊销验收：全部通过 ✅');
